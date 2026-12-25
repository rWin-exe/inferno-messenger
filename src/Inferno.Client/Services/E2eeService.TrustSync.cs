using System.Security.Cryptography;
using System.Text.Json;
using Inferno.Shared.Contracts;
using Inferno.Shared.Crypto;

namespace Inferno.Client.Services;

/// <summary>
/// Verifications that follow the account. Whose safety number the owner
/// compared, and which comparison was taken back, goes into the account's
/// vault as one record (<see cref="VaultRecordKinds.Trust"/>), sealed under
/// the vault key that only the account's confirmed devices hold. Each of
/// them reads it, takes in what is newer
/// (<see cref="DeviceKeyLedger.MergeVerifications"/>) and writes back what
/// the record lacks. The server sees the record's size and when it changed,
/// not whom it names.
/// </summary>
public sealed partial class E2eeService
{
    /// <summary>How often one sync tries again after another device of the account wrote first.</summary>
    private const int VerificationSyncAttempts = 4;

    /// <summary>Most accounts whose devices one sync looks at after it accepted their verified identity; the rest show at their next look.</summary>
    private const int MaxIdentityRechecks = 16;

    private readonly SemaphoreSlim _verificationSyncGate = new(1, 1);
    private int _verificationSyncQueued;

    /// <summary>A verification changed here that the vault may not hold yet.</summary>
    private volatile bool _verificationsUnsent;

    /// <summary>How long a change of a verification waits before it goes into the vault, together with those that follow.</summary>
    internal TimeSpan VerificationPushDelay { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>The newest revision of the vault's record of verifications this device read or wrote.</summary>
    internal long VerificationRecordRevision => _identity?.VerificationRecordRevision ?? 0;

    /// <summary>The newest vault key this device holds, as a copy (for tests).</summary>
    internal VaultKey? NewestVaultKey
    {
        get
        {
            lock (_storeGate)
            {
                return _identity?.VaultKeys.MaxBy(key => key.Version)?.ToVaultKey();
            }
        }
    }

    /// <summary>
    /// Raised (on any thread) when verifications made on another device of
    /// the account made this device accept the identity of these contacts:
    /// what they sent under it can be read now.
    /// </summary>
    public event Action<IReadOnlyList<Guid>>? IdentitiesAcceptedFromVault;

    /// <summary>
    /// Brings this device's verifications and the vault's record in line: it
    /// reads the record, takes in what is newer and writes back what the
    /// record lacks. Only a device that holds the account's keys does;
    /// another keeps its verifications and hands them over once it holds
    /// them. One run at a time; what goes wrong is logged, not thrown.
    /// </summary>
    public Task SyncVerificationsAsync(CancellationToken cancellationToken = default) =>
        SyncVerificationsAsync(vaultKeysTaken: false, cancellationToken);

    /// <param name="vaultKeysTaken">The vault keys sealed for this device were just taken (<see cref="RefreshVaultAsync"/>).</param>
    private async Task SyncVerificationsAsync(bool vaultKeysTaken, CancellationToken cancellationToken)
    {
        if (_stopped)
        {
            return;
        }

        await _verificationSyncGate.WaitAsync(cancellationToken);
        try
        {
            for (var attempt = 1; !await SyncVerificationsOnceAsync(takeVaultKeys: attempt > 1 || !vaultKeysTaken, cancellationToken); attempt++)
            {
                if (attempt == VerificationSyncAttempts)
                {
                    ClientLog.Warning("The verifications did not go into the vault: other devices of the account kept writing first.");
                    break;
                }
            }
        }
        catch (Exception exception) when (
            exception is ApiException or HttpRequestException or E2eeException or JsonException or IOException ||
            (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            ClientLog.Warning(exception, "The verifications could not be brought in line with the account's vault.");
        }
        finally
        {
            _verificationSyncGate.Release();
        }
    }

    /// <summary>
    /// Another device of the account stored a new revision of a vault record
    /// (the realtime event): one this device has not seen is read at once.
    /// </summary>
    public void NoteVaultRecordChanged(string? kind, long revision)
    {
        switch (kind)
        {
            case VaultRecordKinds.Trust when revision > VerificationRecordRevision:
                QueueVerificationSync(TimeSpan.Zero);
                break;
            case VaultRecordKinds.Recovery when revision > RecoveryRecordRevision:
                QueueRecoverySync(TimeSpan.Zero);
                break;
        }
    }

    /// <summary>The owner verified a contact here or took a verification back: it goes into the vault shortly.</summary>
    private void NoteVerificationsChanged()
    {
        _verificationsUnsent = true;
        QueueVerificationSync(VerificationPushDelay);
    }

    private void QueueVerificationSync(TimeSpan delay)
    {
        if (Interlocked.Exchange(ref _verificationSyncQueued, 1) == 1)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            await Task.Delay(delay);
            Interlocked.Exchange(ref _verificationSyncQueued, 0);
            await SyncVerificationsAsync();
        });
    }

    /// <returns>False when another device wrote first or made a new vault key: worth another try.</returns>
    private async Task<bool> SyncVerificationsOnceAsync(bool takeVaultKeys, CancellationToken cancellationToken)
    {
        if (_identity is not { AccountIdentityPublicKey: { } identityKey } identity ||
            _identityUserId is not { } self ||
            session.User?.Id != self ||
            IdentityStatus != AccountIdentityStatus.Certified ||
            HeldBundle(identity) is null)
        {
            return true;
        }

        if (takeVaultKeys)
        {
            // A device of the account may have made a new vault key since (one
            // was removed): only what is sealed under the newest one counts.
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

        VaultKey[] keys;
        lock (_storeGate)
        {
            keys = [.. identity.VaultKeys.Select(stored => stored.ToVaultKey())];
        }

        try
        {
            var newest = keys.MaxBy(key => key.Version)!;
            var record = await api.GetVaultRecordAsync(VaultRecordKinds.Trust, cancellationToken);
            if (record is not null && record.Version > newest.Version)
            {
                // Sealed under a vault key this device does not hold: it can
                // neither read the record nor write over it.
                ClientLog.Information("The vault's record of verifications is sealed under a vault key this device does not hold.");
                return true;
            }

            var held = record is null ? null : OpenVerifications(newest, self, record);
            if (held is not null)
            {
                await TakeVerificationsAsync(self, held, record!.Revision, cancellationToken);
            }

            var local = VerificationDocument.Fit(LocalVerifications(self));
            if (held is null ? local.Count == 0 : VerificationDocument.SameAs(local, VerificationDocument.Fit(held)))
            {
                // The vault holds what this device knows, or this device has
                // nothing to add to a record it cannot use.
                _verificationsUnsent = false;
                return true;
            }

            var expected = record?.Revision ?? 0;
            var box = AccountVaultCrypto.SealRecord(
                newest, self, VaultRecordKinds.Trust, expected + 1, VerificationDocument.Serialize(local));
            try
            {
                await api.PutVaultRecordAsync(
                    VaultRecordKinds.Trust,
                    new PutVaultRecordRequest(identity.DeviceId, expected, newest.Version, box),
                    cancellationToken);
            }
            catch (ApiException exception) when (exception.Code is "vault_record_outdated" or "vault_key_outdated")
            {
                // Another device wrote first, or made a new vault key: read again.
                return false;
            }

            // Its own write is the newest revision this device knows, also
            // where the server had gone back to an older one.
            UpdateIdentity(stored => stored.VerificationRecordRevision = expected + 1);
            _verificationsUnsent = false;
            return true;
        }
        finally
        {
            foreach (var key in keys)
            {
                CryptographicOperations.ZeroMemory(key.Key);
            }
        }
    }

    /// <summary>
    /// The verifications in the vault's record, if they count: sealed under
    /// the newest vault key (a removed device still holds the older ones and
    /// could have sealed something under them), not older than what this
    /// device saw before, and opening as exactly this account's record of
    /// this revision. Null otherwise; this device then writes over it.
    /// </summary>
    private Dictionary<Guid, VerificationEntry>? OpenVerifications(VaultKey newest, Guid self, VaultRecordDto record)
    {
        if (record.Revision < VerificationRecordRevision)
        {
            ClientLog.Warning(
                "The vault names revision {Revision} of the verifications, older than {Seen} seen before; it is not taken.",
                record.Revision,
                VerificationRecordRevision);
            return null;
        }

        if (record.Version != newest.Version)
        {
            ClientLog.Information("The vault's record of verifications is sealed under an older vault key; it is written anew.");
            return null;
        }

        var plaintext = AccountVaultCrypto.TryOpenRecord(newest, self, VaultRecordKinds.Trust, record.Revision, record.Box);
        if (plaintext is null)
        {
            ClientLog.Warning("The vault's record of verifications does not open as this account's; it is written anew.");
            return null;
        }

        try
        {
            var entries = VerificationDocument.TryParse(plaintext);
            if (entries is null)
            {
                ClientLog.Warning("The vault's record of verifications cannot be read; it is written anew.");
            }

            return entries;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    /// <summary>
    /// Takes in the record's verifications. An identity the ledger accepts
    /// because of them counts as accepted by the owner, as if the change had
    /// been confirmed here: nothing remembered of the identity that was in
    /// use is kept for sending, what came under the accepted one is read
    /// again, and the devices the server lists for the account are looked
    /// at once more, so that devices under another identity show as a
    /// change now rather than at the next message.
    /// </summary>
    private async Task TakeVerificationsAsync(
        Guid self,
        Dictionary<Guid, VerificationEntry> held,
        long revision,
        CancellationToken cancellationToken)
    {
        held.Remove(self);
        var merge = _ledger.MergeVerifications(held);
        if (merge.Changed.Count > 0 || revision > VerificationRecordRevision)
        {
            // On disk at once, with the revision: an older one is not taken again.
            UpdateIdentity(stored => stored.VerificationRecordRevision = Math.Max(stored.VerificationRecordRevision, revision));
        }

        if (merge.Accepted.Count == 0)
        {
            return;
        }

        ForgetSendKeys();
        _unknownSenderRechecks.Clear();
        ClientLog.Information(
            "Accepted the identity of {Count} contacts as the owner verified it on another device of the account.",
            merge.Accepted.Count);
        foreach (var userId in merge.Accepted.Take(MaxIdentityRechecks))
        {
            try
            {
                var listed = await api.GetUserDeviceKeysAsync(userId, cancellationToken);
                _ledger.Check(userId, _ledger.Usable(userId, listed.Where(key => key.RevokedAt is null).Select(Ref)));
            }
            catch (Exception exception) when (exception is ApiException or HttpRequestException)
            {
                ClientLog.Warning(exception, "The devices of an account could not be looked at after taking a verification.");
            }
        }

        DeviceKeysAccepted?.Invoke();
        IdentitiesAcceptedFromVault?.Invoke(merge.Accepted);
    }

    /// <summary>This device's entries, without the own account (which is never verified).</summary>
    private Dictionary<Guid, VerificationEntry> LocalVerifications(Guid self)
    {
        var entries = _ledger.Verifications();
        entries.Remove(self);
        return entries;
    }
}
