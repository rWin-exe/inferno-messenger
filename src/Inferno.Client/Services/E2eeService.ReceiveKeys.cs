using System.Security.Cryptography;
using Inferno.Shared.Contracts;
using Inferno.Shared.Crypto;

namespace Inferno.Client.Services;

/// <summary>
/// Rotating receive keys: a device replaces its ECDH and ML-KEM keys every
/// week, certified by the account identity. It keeps the private parts of
/// earlier ones only while something on the server is sealed for them that
/// it still needs: shares of disappearing conversations, which never go
/// into the vault. Ordinary shares it moves into the vault and has the
/// server drop. A server that keeps copies of shares therefore holds
/// nothing a stolen device opens once the keys they were sealed for are
/// gone.
/// </summary>
public sealed partial class E2eeService
{
    /// <summary>How long one pair of receive keys is used.</summary>
    internal static readonly TimeSpan ReceiveKeyLifetime = TimeSpan.FromDays(7);

    /// <summary>How long replaced receive keys stay at least: a sender may still have sealed for them.</summary>
    internal static readonly TimeSpan RetiredReceiveKeyGrace = TimeSpan.FromDays(3);

    /// <summary>How long replaced receive keys stay at most, whatever is still sealed for them.</summary>
    internal static readonly TimeSpan RetiredReceiveKeyMaxAge = TimeSpan.FromDays(90);

    private const int SharesPerPage = 200;

    private readonly SemaphoreSlim _receiveKeyGate = new(1, 1);

    /// <summary>The clock of receive key rotation; replaceable in tests.</summary>
    internal Func<DateTimeOffset> ReceiveKeyClock { get; set; } = () => DateTimeOffset.UtcNow;

    /// <summary>When the replaced receive keys this device still keeps were replaced (for tests).</summary>
    internal IReadOnlyList<DateTimeOffset> RetiredReceiveKeyTimes =>
        _identity is { } identity
            ? [.. identity.Retired.Where(item => item.DeviceId == identity.DeviceId).Select(item => item.RetiredAt).OfType<DateTimeOffset>()]
            : [];

    /// <summary>This device's receive keys: the current ones first, then the ones it replaced.</summary>
    private static IEnumerable<HybridKeys> OwnReceiveKeys(LocalIdentity identity)
    {
        yield return new HybridKeys(identity.PrivateKey, identity.KemPrivateKey);

        // One list throughout: maintenance replaces it rather than changing it.
        var retired = identity.Retired;
        for (var index = retired.Count - 1; index >= 0; index--)
        {
            if (retired[index].DeviceId == identity.DeviceId)
            {
                yield return new HybridKeys(retired[index].PrivateKey, retired[index].KemPrivateKey);
            }
        }
    }

    /// <summary>
    /// Changes the stored identity only while it is still the one a run of
    /// maintenance started with: a device registered anew in between has
    /// keys of its own that must not be touched.
    /// </summary>
    private void UpdateOwnIdentity(LocalIdentity expected, Action<LocalIdentity> change) =>
        UpdateIdentity(stored =>
        {
            if (ReferenceEquals(stored, expected))
            {
                change(stored);
            }
        });

    /// <summary>
    /// Rotates the receive keys when they are due, moves what the server
    /// holds for this device into the vault and lets replaced keys go when
    /// nothing is left for them. Needs the account's keys (identity and
    /// vault key); a device that does not hold them yet does nothing. Safe
    /// to call at any time; one run at a time.
    /// </summary>
    public async Task MaintainReceiveKeysAsync(CancellationToken cancellationToken = default)
    {
        if (!await _receiveKeyGate.WaitAsync(0, cancellationToken))
        {
            return;
        }

        try
        {
            if (_identity is not { AccountIdentityPrivateKey: { } identityKey } identity ||
                session.User?.Id is not { } self ||
                identity.VaultKeys.Count == 0)
            {
                return;
            }

            await FinishPendingReceiveKeysAsync(identity, cancellationToken);
            var now = ReceiveKeyClock();
            if (now - (identity.ReceiveKeysCreatedAt ?? identity.CreatedAt) >= ReceiveKeyLifetime)
            {
                var ecdh = E2eeCrypto.GenerateKeyPair();
                var kem = HybridKem.GenerateKemKeyPair();
                var pending = new PendingReceiveKeys
                {
                    PrivateKey = ecdh.PrivateKey,
                    PublicKey = ecdh.PublicKey,
                    KemPrivateKey = kem.PrivateKey,
                    KemPublicKey = kem.PublicKey,
                    IdentitySignature = AccountIdentityCrypto.CertifyDevice(
                        identityKey, self, identity.DeviceId, ecdh.PublicKey, identity.SigningPublicKey, kem.PublicKey),
                    CreatedAt = now
                };

                // Written down before the server hears of them: should its
                // answer get lost, the next run sends them again instead of
                // leaving the server with keys whose private parts are gone.
                UpdateOwnIdentity(identity, stored => stored.PendingReceiveKeys = pending);
                await FinishPendingReceiveKeysAsync(identity, cancellationToken);
            }

            await SweepSharesAsync(identity, cancellationToken);
        }
        catch (Exception exception) when (exception is ApiException or HttpRequestException or TaskCanceledException)
        {
            // Tried again on the next run.
            ClientLog.Warning(exception, "The receive keys of this device could not be maintained.");
        }
        finally
        {
            _receiveKeyGate.Release();
        }
    }

    private async Task FinishPendingReceiveKeysAsync(LocalIdentity identity, CancellationToken cancellationToken)
    {
        if (identity.PendingReceiveKeys is not { } pending)
        {
            return;
        }

        try
        {
            await api.RotateReceiveKeysAsync(
                identity.DeviceId,
                new RotateReceiveKeysRequest(pending.PublicKey, pending.KemPublicKey, pending.IdentitySignature),
                cancellationToken);
        }
        catch (ApiException exception) when (exception.Code is "device_certificate_invalid" or "identity_missing" or "device_not_found")
        {
            // Certified by an identity the account no longer has, or for a
            // device that is gone: these keys never become the device's.
            ClientLog.Warning("New receive keys were refused ({Code}); they are dropped.", exception.Code);
            UpdateOwnIdentity(identity, stored => stored.PendingReceiveKeys = null);
            return;
        }

        var now = ReceiveKeyClock();
        UpdateOwnIdentity(identity, stored =>
        {
            // A new list, not a changed one: decryption may be reading the old.
            stored.Retired =
            [
                .. stored.Retired,
                new RetiredIdentity
                {
                    DeviceId = stored.DeviceId,
                    PrivateKey = stored.PrivateKey,
                    KemPrivateKey = stored.KemPrivateKey,
                    RetiredAt = now
                }
            ];
            stored.PrivateKey = pending.PrivateKey;
            stored.PublicKey = pending.PublicKey;
            stored.KemPrivateKey = pending.KemPrivateKey;
            stored.KemPublicKey = pending.KemPublicKey;
            stored.ReceiveKeysCreatedAt = pending.CreatedAt;
            stored.PendingReceiveKeys = null;
        });

        // The own device keys changed: what sending remembered of them is stale.
        ForgetSendKeys();
        ClientLog.Information("This device has new receive keys.");
    }

    /// <summary>
    /// Goes through the shares the server holds for this device. Ordinary
    /// ones go into the vault (where most are already) and then off the
    /// server. Shares of disappearing conversations stay while their
    /// messages live; one that opens only with a replaced key keeps that
    /// key. Replaced keys nothing keeps (after a grace period), and any
    /// older than <see cref="RetiredReceiveKeyMaxAge"/>, are deleted.
    /// </summary>
    private async Task SweepSharesAsync(LocalIdentity identity, CancellationToken cancellationToken)
    {
        var current = new HybridKeys(identity.PrivateKey, identity.KemPrivateKey);
        var retired = identity.Retired.Where(item => item.DeviceId == identity.DeviceId).ToArray();
        var stillNeeded = new HashSet<string>(StringComparer.Ordinal);
        long after = 0;
        while (true)
        {
            var page = await api.GetDeviceSharesAsync(identity.DeviceId, after, SharesPerPage, cancellationToken);
            var release = new List<(SenderKeyId Id, SenderKeyRef Ref)>();
            foreach (var share in page)
            {
                after = Math.Max(after, share.Id);
                var kind = share.IsWhisper ? "whisper" : "room";
                var context = new E2eeSenderKeyContext(
                    share.ConversationId,
                    share.SenderUserId,
                    share.SenderDeviceId,
                    share.KeyId,
                    share.Ephemeral ? E2eeV2Crypto.EphemeralKind(kind) : kind);
                var root = E2eeV2Crypto.TryUnwrapSenderKey(share.Share, context, identity.DeviceId, current);
                RetiredIdentity? openedBy = null;
                foreach (var candidate in retired)
                {
                    if (root is not null)
                    {
                        break;
                    }

                    root = E2eeV2Crypto.TryUnwrapSenderKey(
                        share.Share, context, identity.DeviceId, new HybridKeys(candidate.PrivateKey, candidate.KemPrivateKey));
                    openedBy = root is null ? null : candidate;
                }

                var id = new SenderKeyId(share.ConversationId, share.SenderDeviceId, share.KeyId);
                try
                {
                    if (share.Ephemeral)
                    {
                        // Needed while its messages live; never in the vault.
                        if (openedBy is not null)
                        {
                            stillNeeded.Add(openedBy.PrivateKey);
                        }

                        continue;
                    }

                    if (root is not null)
                    {
                        QueueVaultEntry(id, share.SenderUserId, kind, root);
                    }

                    // Into the vault, or opening with nothing this device
                    // has: of no use on the server either way.
                    release.Add((id, new SenderKeyRef(share.SenderDeviceId, share.KeyId)));
                }
                finally
                {
                    if (root is not null)
                    {
                        CryptographicOperations.ZeroMemory(root);
                    }
                }
            }

            if (release.Count > 0)
            {
                await FlushVaultEntriesAsync();

                // Only what the vault really holds now goes off the server.
                var safe = release.Where(item => !_vaultQueue.ContainsKey(item.Id)).Select(item => item.Ref).ToArray();
                foreach (var part in safe.Chunk(MaxKeysPerQuery))
                {
                    await api.ReleaseDeviceSharesAsync(identity.DeviceId, new ReleaseSharesRequest(part), cancellationToken);
                }
            }

            if (page.Count < SharesPerPage)
            {
                break;
            }
        }

        var now = ReceiveKeyClock();
        var forgotten = 0;
        UpdateOwnIdentity(identity, stored =>
        {
            var kept = stored.Retired
                .Where(item => !(item.DeviceId == stored.DeviceId &&
                    item.RetiredAt is { } retiredAt &&
                    (now - retiredAt >= RetiredReceiveKeyMaxAge ||
                     (now - retiredAt >= RetiredReceiveKeyGrace && !stillNeeded.Contains(item.PrivateKey)))))
                .ToList();
            forgotten = stored.Retired.Count - kept.Count;
            if (forgotten > 0)
            {
                stored.Retired = kept;
            }
        });
        if (forgotten > 0)
        {
            ClientLog.Information("Deleted {Count} replaced receive keys of this device.", forgotten);
        }
    }
}
