using System.Security.Cryptography;
using Inferno.Client.Localization;
using Inferno.Shared;
using Inferno.Shared.Contracts;
using Inferno.Shared.Crypto;

namespace Inferno.Client.Services;

public enum AccountIdentityStatus
{
    /// <summary>Encryption is not set up on this device yet.</summary>
    Unavailable,

    /// <summary>This device holds the account identity and is certified by it.</summary>
    Certified,

    /// <summary>
    /// The account has an identity this device does not hold: another of the
    /// account's devices has to confirm it (or the recovery key brings it).
    /// </summary>
    AwaitingApproval,

    /// <summary>
    /// This device holds an identity, and the server now names another one
    /// for the account. Either the owner replaced it from another device, or
    /// somebody else did (a stolen session, the server itself). The device
    /// keeps its identity until the owner says which it was.
    /// </summary>
    Replaced
}

/// <summary>
/// The account identity key on this device: created by the account's first
/// device, certifying each device of the account, handed from one device to
/// the next (see <see cref="AccountIdentityCrypto"/>).
/// </summary>
public sealed partial class E2eeService
{
    private readonly SemaphoreSlim _accountIdentityGate = new(1, 1);

    public AccountIdentityStatus IdentityStatus { get; private set; }

    /// <summary>
    /// The account identity's fingerprint in groups of four, or null. While
    /// <see cref="AccountIdentityStatus.Replaced"/>: of the identity this
    /// device holds, not of the one the server names.
    /// </summary>
    public string? AccountIdentityFingerprint { get; private set; }

    /// <summary>While <see cref="AccountIdentityStatus.Replaced"/>: the fingerprint of the identity the server names.</summary>
    public string? ReplacingIdentityFingerprint { get; private set; }

    /// <summary>Active devices of the account that its identity has not certified yet (not this one).</summary>
    public IReadOnlyList<DeviceKeyDto> DevicesAwaitingApproval { get; private set; } = [];

    /// <summary>Raised (on any thread) when the values above changed.</summary>
    public event Action? AccountIdentityChanged;

    private async Task RefreshAccountIdentityInBackgroundAsync()
    {
        try
        {
            await RefreshAccountIdentityAsync();
        }
        catch (Exception exception)
        {
            ClientLog.Warning(exception, "Could not bring the account identity up to date.");
        }
    }

    /// <summary>
    /// Brings the account identity on this device up to date: a device that
    /// holds it certifies itself, and one that does not fetches it if
    /// another device handed it over. (The account's first device created
    /// it when it registered.)
    /// </summary>
    public async Task RefreshAccountIdentityAsync(CancellationToken cancellationToken = default)
    {
        await RefreshAccountIdentityCoreAsync(cancellationToken);
        if (IdentityStatus == AccountIdentityStatus.Certified)
        {
            await RefreshVaultAsync(cancellationToken);
        }
    }

    private async Task RefreshAccountIdentityCoreAsync(CancellationToken cancellationToken)
    {
        if (_identity is null || session.User?.Id is not { } self)
        {
            SetAccountIdentityState(AccountIdentityStatus.Unavailable, null, []);
            return;
        }

        await _accountIdentityGate.WaitAsync(cancellationToken);
        try
        {
            var own = await api.GetMyDeviceKeysAsync(cancellationToken);
            var serverKey = IdentityKeyOf(own);
            if (serverKey is null)
            {
                SetAccountIdentityState(AccountIdentityStatus.Unavailable, null, []);
                return;
            }

            if (!string.Equals(_identity.AccountIdentityPublicKey, serverKey, StringComparison.Ordinal))
            {
                if (_identity.AccountIdentityPrivateKey is not null &&
                    _identity.AccountIdentityPublicKey is { } held)
                {
                    // Never dropped on the server's word. The one who
                    // replaced it may be the owner on another device, or
                    // somebody with a stolen session; only the owner can
                    // tell, and until then this device can still put its
                    // identity back.
                    ClientLog.Warning("The server names another account identity than the one this device holds.");
                    SetAccountIdentityState(AccountIdentityStatus.Replaced, held, [], serverKey);
                    return;
                }

                SetAccountIdentityState(AccountIdentityStatus.AwaitingApproval, serverKey, []);
                await TakeIdentityTransfersCoreAsync(self, serverKey, cancellationToken);
                return;
            }

            await CertifySelfIfNeededAsync(self, serverKey, own, cancellationToken);
            SetAccountIdentityState(AccountIdentityStatus.Certified, serverKey, Uncertified(self, serverKey, own));
        }
        finally
        {
            _accountIdentityGate.Release();
        }
    }

    /// <summary>
    /// Fetches an identity another device of the account handed over to this
    /// one; with it come the vault and the verifications it holds.
    /// </summary>
    public async Task TakeIdentityTransfersAsync(CancellationToken cancellationToken = default)
    {
        if (_identity is null || session.User?.Id is not { } self ||
            IdentityStatus != AccountIdentityStatus.AwaitingApproval)
        {
            return;
        }

        var took = false;
        await _accountIdentityGate.WaitAsync(cancellationToken);
        try
        {
            var serverKey = IdentityKeyOf(await api.GetMyDeviceKeysAsync(cancellationToken));
            if (serverKey is not null)
            {
                took = await TakeIdentityTransfersCoreAsync(self, serverKey, cancellationToken);
            }
        }
        finally
        {
            _accountIdentityGate.Release();
        }

        if (took)
        {
            await RefreshVaultAsync(cancellationToken);
        }
    }

    /// <summary>
    /// Replaces the account identity with a new one held by this device, for
    /// an owner who lost every device with the old one (and the recovery key).
    /// Every contact has to confirm the change. The server asks for the
    /// password: a session alone must not be enough.
    /// </summary>
    public async Task CreateNewAccountIdentityAsync(
        string currentPassword,
        string? twoFactorCode = null,
        CancellationToken cancellationToken = default)
    {
        if (_identity is null || session.User?.Id is null)
        {
            throw new InvalidOperationException("The E2EE device key is not ready.");
        }

        if (_identity.AccountIdentityPrivateKey is not null)
        {
            // A device that holds an identity has nothing to replace: it
            // can confirm other devices, or put its own back.
            throw new E2eeException(AppLocalization.Translate("Dieses Gerät hält bereits eine Konto-Identität."));
        }

        // A new identity, a new vault key (the next version: what the old
        // ones sealed stays unreadable without them) and a new recovery key.
        var pair = AccountIdentityCrypto.Generate();
        var state = await api.GetVaultKeyStateAsync(cancellationToken);
        await api.ReplaceAccountIdentityAsync(
            ReplacementOf(pair.PrivateKey, pair.PublicKey, currentPassword, twoFactorCode),
            cancellationToken);
        StoreBundle(
            new AccountKeyBundle(pair.PrivateKey, [AccountVaultCrypto.NewVaultKey(state.Version + 1)], AccountVaultCrypto.NewRecoveryKey()),
            pair.PublicKey);
        UpdateIdentity(stored =>
        {
            stored.RecoveryKeyConfirmed = false;
            stored.RecoveryKeyAt = NextRecoveryTime(DateTimeOffset.MinValue);
            stored.RecoveryKeyReason = RecoveryKeyReason.Created;
        });
        ClientLog.Warning("Replaced the account identity with a new one held by this device.");
        await RefreshAccountIdentityAsync(cancellationToken);
    }

    /// <summary>
    /// Renews the account identity on a device that holds it, for an owner
    /// who fears that a removed device is in other hands: that device holds
    /// the identity and could, with the server's help, confirm devices for
    /// the account. The new identity comes with a new vault key and a new
    /// recovery key; the vault keys held so far stay, so that the history
    /// stays readable here, on every device confirmed later and with the new
    /// recovery key. The account's other devices ask whether the owner did
    /// this and are confirmed anew; every contact has to confirm the change.
    /// Needs the password and, if set up, a second factor.
    /// </summary>
    public async Task RenewAccountIdentityAsync(
        string currentPassword,
        string? twoFactorCode = null,
        CancellationToken cancellationToken = default)
    {
        await _accountIdentityGate.WaitAsync(cancellationToken);
        try
        {
            if (_identity is not { } identity ||
                HeldBundle(identity) is not { } bundle ||
                session.User?.Id is null ||
                IdentityStatus != AccountIdentityStatus.Certified)
            {
                throw new E2eeException(AppLocalization.Translate("Dieses Gerät hält die Schlüssel deines Kontos nicht."));
            }

            var pair = AccountIdentityCrypto.Generate();
            var state = await api.GetVaultKeyStateAsync(cancellationToken);
            var next = AccountVaultCrypto.NewVaultKey(Math.Max(state.Version, bundle.CurrentVaultKey.Version) + 1);
            await api.ReplaceAccountIdentityAsync(
                ReplacementOf(pair.PrivateKey, pair.PublicKey, currentPassword, twoFactorCode),
                cancellationToken);
            var previousAt = identity.RecoveryKeyAt;
            StoreBundle(new AccountKeyBundle(pair.PrivateKey, [.. bundle.VaultKeys, next], AccountVaultCrypto.NewRecoveryKey()), pair.PublicKey);
            UpdateIdentity(stored =>
            {
                stored.RecoveryKeyConfirmed = false;
                stored.RecoveryKeyAt = NextRecoveryTime(previousAt);
                stored.RecoveryKeyReason = RecoveryKeyReason.IdentityRenewed;
            });
            CryptographicOperations.ZeroMemory(next.Key);
        }
        finally
        {
            _accountIdentityGate.Release();
        }

        ClientLog.Warning("Renewed the account identity on this device; the vault stays.");
        await RefreshAccountIdentityAsync(cancellationToken);
    }

    /// <summary>
    /// While <see cref="AccountIdentityStatus.Replaced"/>, the owner says
    /// "that was not me": the identity this device holds goes back onto the
    /// server. Needs the password, like every replacement.
    /// </summary>
    public async Task RestoreAccountIdentityAsync(
        string currentPassword,
        string? twoFactorCode = null,
        CancellationToken cancellationToken = default)
    {
        if (_identity is not { AccountIdentityPrivateKey: { } heldPrivate, AccountIdentityPublicKey: { } held } ||
            session.User?.Id is null)
        {
            throw new InvalidOperationException("This device holds no account identity.");
        }

        await api.ReplaceAccountIdentityAsync(ReplacementOf(heldPrivate, held, currentPassword, twoFactorCode), cancellationToken);
        ClientLog.Warning("Put the account identity this device holds back onto the server.");
        await RefreshAccountIdentityAsync(cancellationToken);
    }

    /// <summary>
    /// While <see cref="AccountIdentityStatus.Replaced"/>, the owner says
    /// "that was me, on another device": this device gives up the identity
    /// it holds and waits to be confirmed under the new one.
    /// </summary>
    public async Task AcceptReplacedAccountIdentityAsync(CancellationToken cancellationToken = default)
    {
        if (_identity is null || IdentityStatus != AccountIdentityStatus.Replaced)
        {
            return;
        }

        await _accountIdentityGate.WaitAsync(cancellationToken);
        try
        {
            StoreAccountIdentity(null, null);
            UpdateIdentity(stored => stored.RecoveryKey = null);
            ClientLog.Warning("Gave up the previous account identity on the user's request.");
        }
        finally
        {
            _accountIdentityGate.Release();
        }

        await RefreshAccountIdentityAsync(cancellationToken);
    }

    /// <summary>The request that puts <paramref name="publicKey"/> on the server, with its certificate for this device.</summary>
    private ReplaceAccountIdentityRequest ReplacementOf(string privateKey, string publicKey, string currentPassword, string? twoFactorCode)
    {
        var identity = _identity!;
        return new ReplaceAccountIdentityRequest(
            publicKey,
            identity.DeviceId,
            AccountIdentityCrypto.CertifyDevice(
                privateKey,
                session.User!.Id,
                identity.DeviceId,
                identity.PublicKey,
                identity.SigningPublicKey,
                identity.KemPublicKey),
            currentPassword,
            string.IsNullOrWhiteSpace(twoFactorCode) ? null : twoFactorCode.Trim());
    }

    /// <returns>True when this device took the identity.</returns>
    private async Task<bool> TakeIdentityTransfersCoreAsync(Guid self, string serverKey, CancellationToken cancellationToken)
    {
        var identity = _identity!;
        var transfers = HoldIdentityTransfers(await api.TakeIdentityTransfersAsync(identity.DeviceId, cancellationToken));
        if (transfers.Length == 0)
        {
            return false;
        }

        // Who the server lists as a device of the account says nothing
        // about who may hand the identity over: only a device the owner
        // compared with this one does (see OpenIdentityTransfer).
        var own = await api.GetMyDeviceKeysAsync(cancellationToken);
        foreach (var transfer in transfers)
        {
            if (OpenIdentityTransfer(transfer, self, identity, serverKey, own) is not { } bundle)
            {
                continue;
            }

            StoreBundle(bundle, serverKey);
            await CertifySelfIfNeededAsync(self, serverKey, own, cancellationToken);
            ClientLog.Information("Received the account identity from device {DeviceId}.", transfer.FromDeviceId);
            SetAccountIdentityState(AccountIdentityStatus.Certified, serverKey, Uncertified(self, serverKey, own));
            FinishPairingOnNewDevice(transfer.FromDeviceId, own);
            return true;
        }

        return false;
    }

    private async Task CertifySelfIfNeededAsync(
        Guid self,
        string serverKey,
        IReadOnlyList<DeviceKeyDto> own,
        CancellationToken cancellationToken)
    {
        var identity = _identity!;
        var mine = own.FirstOrDefault(key => key.DeviceId == identity.DeviceId);
        if (mine is not null &&
            AccountIdentityCrypto.IsCertified(serverKey, mine.IdentitySignature, self, mine.DeviceId, mine.PublicKey, mine.SigningPublicKey, mine.KemPublicKey))
        {
            return;
        }

        var certificate = AccountIdentityCrypto.CertifyDevice(
            identity.AccountIdentityPrivateKey!,
            self,
            identity.DeviceId,
            identity.PublicKey,
            identity.SigningPublicKey,
            identity.KemPublicKey);
        await api.CertifyDeviceAsync(identity.DeviceId, new DeviceCertificateRequest(certificate), cancellationToken);
    }

    private IReadOnlyList<DeviceKeyDto> Uncertified(Guid self, string serverKey, IReadOnlyList<DeviceKeyDto> own) =>
        own
            .Where(key => key.DeviceId != _identity?.DeviceId &&
                          key.RevokedAt is null &&
                          !AccountIdentityCrypto.IsCertified(serverKey, key.IdentitySignature, self, key.DeviceId, key.PublicKey, key.SigningPublicKey, key.KemPublicKey))
            .ToArray();

    private static string? IdentityKeyOf(IEnumerable<DeviceKeyDto> keys) =>
        keys.Select(key => key.AccountIdentityKey).FirstOrDefault(key => !string.IsNullOrWhiteSpace(key));

    private void StoreAccountIdentity(string? privateKey, string? publicKey)
    {
        lock (_storeGate)
        {
            if (_identity is not { } identity || _identityUserId is not { } userId)
            {
                return;
            }

            identity.AccountIdentityPrivateKey = privateKey;
            identity.AccountIdentityPublicKey = publicKey;
            if (privateKey is not null && publicKey is not null)
            {
                _ledger.SetOwnIdentity(userId, publicKey);
            }

            RememberLedgerIn(identity);
            PersistIdentity(identity, userId);
        }
    }

    private void SetAccountIdentityState(
        AccountIdentityStatus status,
        string? identityKey,
        IReadOnlyList<DeviceKeyDto> awaiting,
        string? replacingKey = null)
    {
        IdentityStatus = status;
        AccountIdentityFingerprint = identityKey is null ? null : FormatIdentityFingerprint(identityKey);
        ReplacingIdentityFingerprint = replacingKey is null ? null : FormatIdentityFingerprint(replacingKey);
        DevicesAwaitingApproval = awaiting;
        AccountIdentityChanged?.Invoke();
    }

    private static string FormatIdentityFingerprint(string identityKey)
    {
        var hex = AccountIdentityCrypto.Fingerprint(identityKey).ToUpperInvariant()[..32];
        return string.Join(' ', Enumerable.Range(0, 8).Select(index => hex.Substring(index * 4, 4)));
    }
}
