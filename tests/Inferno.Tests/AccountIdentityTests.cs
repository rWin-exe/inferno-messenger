using Inferno.Client.Services;
using Inferno.Shared.Crypto;
using Xunit;

namespace Inferno.Tests;

/// <summary>
/// The account identity key certifies an account's devices: contacts accept a
/// certified device without asking and leave out one the owner did not
/// certify (it may be the server's).
/// </summary>
public sealed class AccountIdentityTests
{
    private static readonly Guid Anna = Guid.NewGuid();

    private sealed class Account(Guid userId)
    {
        public Guid UserId { get; } = userId;
        public E2eeKeyPair Identity { get; } = AccountIdentityCrypto.Generate();

        public DeviceKeyRef Device(bool certified = true, bool revoked = false, E2eeKeyPair? identity = null)
        {
            var encryption = E2eeCrypto.GenerateKeyPair();
            var signing = E2eeCrypto.GenerateSigningKeyPair();
            var kem = HybridKem.GenerateKemKeyPair();
            var deviceId = Guid.NewGuid();
            var by = identity ?? Identity;
            return new DeviceKeyRef(
                deviceId,
                encryption.PublicKey,
                signing.PublicKey,
                kem.PublicKey,
                by.PublicKey,
                certified
                    ? AccountIdentityCrypto.CertifyDevice(by.PrivateKey, UserId, deviceId, encryption.PublicKey, signing.PublicKey, kem.PublicKey)
                    : null,
                revoked);
        }
    }

    [Fact]
    public void A_new_certified_device_is_accepted_without_asking()
    {
        var anna = new Account(Anna);
        var laptop = anna.Device();
        var ledger = new DeviceKeyLedger();
        ledger.Introduce(Anna, [laptop]);
        Assert.Equal(DeviceKeyLedger.IdentityPinOf(anna.Identity.PublicKey), ledger.PinnedIdentity(Anna));

        // A reinstallation: a new device the owner certified.
        var reinstalled = anna.Device();
        Assert.True(ledger.Check(Anna, [laptop, reinstalled]));
        Assert.Empty(ledger.PendingUsers);

        // Remembered after a restart.
        var restarted = new DeviceKeyLedger(ledger.Snapshot().Accepted);
        Assert.True(restarted.Check(Anna, [reinstalled]));
    }

    [Fact]
    public void A_device_the_owner_did_not_certify_gets_nothing_and_counts_for_nothing()
    {
        var anna = new Account(Anna);
        var laptop = anna.Device();
        var slippedIn = anna.Device(certified: false);
        var ledger = new DeviceKeyLedger();

        Assert.Equal([laptop], ledger.Usable(Anna, [laptop, slippedIn]));
        Assert.True(ledger.Check(Anna, ledger.Usable(Anna, [laptop, slippedIn])));
        Assert.False(ledger.Check(Anna, [slippedIn]));
        Assert.Equal(SenderStatus.NotCertified, ledger.JudgeSender(Anna, slippedIn, [laptop, slippedIn]));

        // Accepting changes nothing about that: there is no change to accept.
        Assert.Empty(ledger.PendingUsers);
        Assert.False(ledger.AcceptPending());
    }

    [Fact]
    public void An_account_whose_identity_certifies_nothing_listed_is_not_accepted()
    {
        var anna = new Account(Anna);
        var ledger = new DeviceKeyLedger();

        // Only uncertified devices, or a certificate of another identity than the one named.
        var forged = anna.Device() with { IdentityKey = AccountIdentityCrypto.Generate().PublicKey };
        Assert.Empty(ledger.Usable(Anna, [anna.Device(certified: false), forged]));
        Assert.False(ledger.IsKnown(Anna));
    }

    [Fact]
    public void A_revoked_device_the_identity_certified_still_verifies_old_messages()
    {
        var anna = new Account(Anna);
        var laptop = anna.Device();
        var old = anna.Device(revoked: true);
        var ledger = new DeviceKeyLedger();

        Assert.Equal(SenderStatus.Accepted, ledger.JudgeSender(Anna, old, [laptop, old]));
    }

    [Fact]
    public void Another_identity_is_a_change_the_user_has_to_accept()
    {
        var anna = new Account(Anna);
        var laptop = anna.Device();
        var ledger = new DeviceKeyLedger();
        ledger.Introduce(Anna, [laptop]);

        var forged = AccountIdentityCrypto.Generate();
        var underForged = anna.Device(identity: forged);
        Assert.Contains(underForged, ledger.Usable(Anna, [laptop, underForged]));
        Assert.False(ledger.Check(Anna, [laptop, underForged]));
        Assert.Contains(Anna, ledger.PendingUsers);
        Assert.Equal(SenderStatus.IdentityChanged, ledger.JudgeSender(Anna, underForged, [underForged]));
        Assert.Equal(DeviceKeyLedger.IdentityPinOf(anna.Identity.PublicKey), ledger.PinnedIdentity(Anna));

        // Pending changes are not remembered over a restart.
        Assert.Empty(new DeviceKeyLedger(ledger.Snapshot().Accepted).PendingUsers);

        // Accepted: the new identity replaces the remembered one.
        Assert.True(ledger.AcceptPending());
        Assert.Equal(DeviceKeyLedger.IdentityPinOf(forged.PublicKey), ledger.PinnedIdentity(Anna));
        Assert.True(ledger.Check(Anna, [anna.Device(identity: forged)]));
        Assert.False(ledger.Check(Anna, [laptop]));
    }

    [Fact]
    public void The_own_account_is_accepted_with_the_identity_this_device_holds()
    {
        var anna = new Account(Anna);
        var ledger = new DeviceKeyLedger();
        ledger.SetOwnIdentity(Anna, anna.Identity.PublicKey);

        // The server names another identity for the own account: a change.
        var serverIdentity = AccountIdentityCrypto.Generate();
        Assert.False(ledger.Check(Anna, [anna.Device(identity: serverIdentity)]));
        Assert.Contains(Anna, ledger.PendingUsers);

        // Holding an identity settles it.
        ledger.SetOwnIdentity(Anna, serverIdentity.PublicKey);
        Assert.Empty(ledger.PendingUsers);
        Assert.True(ledger.Check(Anna, [anna.Device(identity: serverIdentity)]));
    }

    [Fact]
    public void The_identity_is_handed_to_another_device_of_the_account_only()
    {
        var anna = new Account(Anna);
        var from = E2eeCrypto.GenerateSigningKeyPair();
        var toEcdh = E2eeCrypto.GenerateKeyPair();
        var toKem = HybridKem.GenerateKemKeyPair();
        var to = new HybridKeys(toEcdh.PrivateKey, toKem.PrivateKey);
        var toRecipient = new HybridRecipient(toEcdh.PublicKey, toKem.PublicKey);
        var fromDevice = Guid.NewGuid();
        var toDevice = Guid.NewGuid();
        var bundle = new AccountKeyBundle(anna.Identity.PrivateKey, [AccountVaultCrypto.NewVaultKey(1)], AccountVaultCrypto.NewRecoveryKey());
        var envelope = AccountIdentityCrypto.WrapForDevice(bundle, Anna, fromDevice, from.PrivateKey, toDevice, toRecipient);

        var opened = AccountIdentityCrypto.TryUnwrapForDevice(envelope, Anna, fromDevice, from.PublicKey, toDevice, to);
        Assert.NotNull(opened);
        Assert.Equal(anna.Identity.PrivateKey, opened.IdentityPrivateKey);
        Assert.Equal(bundle.RecoveryKey, opened.RecoveryKey);
        Assert.Equal(bundle.VaultKeys[0].Key, Assert.Single(opened.VaultKeys).Key);
        // Another sender key, account or target opens nothing.
        Assert.Null(AccountIdentityCrypto.TryUnwrapForDevice(envelope, Anna, fromDevice, E2eeCrypto.GenerateSigningKeyPair().PublicKey, toDevice, to));
        Assert.Null(AccountIdentityCrypto.TryUnwrapForDevice(envelope, Guid.NewGuid(), fromDevice, from.PublicKey, toDevice, to));
        Assert.Null(AccountIdentityCrypto.TryUnwrapForDevice(envelope, Anna, fromDevice, from.PublicKey, Guid.NewGuid(), to));
        Assert.Null(AccountIdentityCrypto.TryUnwrapForDevice(envelope, Anna, fromDevice, from.PublicKey, toDevice, to with { EcdhPrivateKey = E2eeCrypto.GenerateKeyPair().PrivateKey }));
        Assert.Null(AccountIdentityCrypto.TryUnwrapForDevice(envelope, Anna, fromDevice, from.PublicKey, toDevice, to with { KemPrivateKey = HybridKem.GenerateKemKeyPair().PrivateKey }));
        // The signature covers the box: one from another transfer does not fit.
        var other = AccountIdentityCrypto.WrapForDevice(bundle, Anna, fromDevice, from.PrivateKey, toDevice, toRecipient);
        Assert.Null(AccountIdentityCrypto.TryUnwrapForDevice(SwapBox(envelope, other), Anna, fromDevice, from.PublicKey, toDevice, to));
    }

    private static string SwapBox(string envelope, string from)
    {
        var target = System.Text.Json.Nodes.JsonNode.Parse(envelope)!;
        target["box"] = System.Text.Json.Nodes.JsonNode.Parse(from)!["box"]!.GetValue<string>();
        return target.ToJsonString();
    }
}
