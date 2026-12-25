using Inferno.Client.Services;
using Inferno.Shared.Crypto;
using Xunit;

namespace Inferno.Tests;

/// <summary>
/// "Verified" is the identity whose safety number the owner compared. Only
/// the identity this device uses can be verified, and a change of it never
/// passes for verified.
/// </summary>
public sealed class ContactVerificationTests
{
    private static readonly Guid Anna = Guid.Parse("00000000-0000-0000-0000-00000000000a");
    private static readonly Guid Bert = Guid.Parse("00000000-0000-0000-0000-00000000000b");
    private static readonly Guid Carla = Guid.Parse("00000000-0000-0000-0000-00000000000c");

    [Fact]
    public void Only_the_accepted_identity_can_be_verified()
    {
        var bert = AccountIdentityCrypto.Generate();
        var ledger = new DeviceKeyLedger();

        // Nothing accepted yet: nothing to verify.
        Assert.False(ledger.MarkVerified(Bert, Pin(bert)));
        ledger.Introduce(Bert, [Device(Bert, bert)]);
        Assert.Equal(ContactVerification.Unverified, ledger.VerificationOf(Bert));

        // A number compared for another identity says nothing about this one.
        Assert.False(ledger.MarkVerified(Bert, Pin(AccountIdentityCrypto.Generate())));
        Assert.False(ledger.MarkVerified(Bert, string.Empty));
        Assert.Equal(ContactVerification.Unverified, ledger.VerificationOf(Bert));

        Assert.True(ledger.MarkVerified(Bert, Pin(bert)));
        Assert.Equal(ContactVerification.Verified, ledger.VerificationOf(Bert));
        // Others are not touched.
        Assert.Equal(ContactVerification.Unverified, ledger.VerificationOf(Carla));
    }

    [Fact]
    public void A_new_identity_turns_verified_into_changed_until_it_is_compared_again()
    {
        var bert = AccountIdentityCrypto.Generate();
        var ledger = VerifiedLedger(bert);
        var replaced = AccountIdentityCrypto.Generate();

        Assert.False(ledger.Check(Bert, [Device(Bert, replaced)]));
        Assert.Equal(ContactVerification.Changed, ledger.VerificationOf(Bert));

        // Nothing is verified while the change waits, neither the old
        // identity nor the new one.
        Assert.False(ledger.MarkVerified(Bert, Pin(bert)));
        Assert.False(ledger.MarkVerified(Bert, Pin(replaced)));

        // Accepting the change is not comparing the new number.
        Assert.True(ledger.AcceptPending());
        Assert.Equal(ContactVerification.Changed, ledger.VerificationOf(Bert));

        Assert.True(ledger.MarkVerified(Bert, Pin(replaced)));
        Assert.Equal(ContactVerification.Verified, ledger.VerificationOf(Bert));
    }

    [Fact]
    public void Coming_back_to_the_verified_identity_is_verified_again()
    {
        var bert = AccountIdentityCrypto.Generate();
        var ledger = VerifiedLedger(bert);
        ledger.Check(Bert, [Device(Bert, AccountIdentityCrypto.Generate())]);
        ledger.AcceptPending();
        Assert.Equal(ContactVerification.Changed, ledger.VerificationOf(Bert));

        // The identity that was compared, accepted once more: the same number.
        Assert.False(ledger.Check(Bert, [Device(Bert, bert)]));
        Assert.Equal(ContactVerification.Changed, ledger.VerificationOf(Bert));
        ledger.AcceptPending();
        Assert.Equal(ContactVerification.Verified, ledger.VerificationOf(Bert));
    }

    [Fact]
    public void A_withdrawn_verification_is_unverified_whatever_the_identity()
    {
        var bert = AccountIdentityCrypto.Generate();
        var ledger = VerifiedLedger(bert);
        Assert.True(ledger.WithdrawVerification(Bert));
        Assert.Equal(ContactVerification.Unverified, ledger.VerificationOf(Bert));
        Assert.False(ledger.WithdrawVerification(Bert));

        // Taken back while changed: the change itself still waits.
        var changed = VerifiedLedger(bert);
        changed.Check(Bert, [Device(Bert, AccountIdentityCrypto.Generate())]);
        Assert.True(changed.WithdrawVerification(Bert));
        Assert.Equal(ContactVerification.Unverified, changed.VerificationOf(Bert));
        Assert.Contains(Bert, changed.PendingUsers);
    }

    [Fact]
    public void The_verification_is_remembered_with_the_accepted_identities()
    {
        var bert = AccountIdentityCrypto.Generate();
        var ledger = VerifiedLedger(bert);
        var (accepted, verified) = ledger.Snapshot();
        Assert.Equal(Pin(bert), verified[Bert].Pin);
        Assert.Equal(ContactVerification.Verified, new DeviceKeyLedger(accepted, verified).VerificationOf(Bert));

        // A change accepted before the restart is still a change after it.
        ledger.Check(Bert, [Device(Bert, AccountIdentityCrypto.Generate())]);
        ledger.AcceptPending();
        var (acceptedLater, verifiedLater) = ledger.Snapshot();
        Assert.Equal(ContactVerification.Changed, new DeviceKeyLedger(acceptedLater, verifiedLater).VerificationOf(Bert));

        // And one taken back stays taken back: kept as taken back, so that
        // the account's other devices learn of it.
        ledger.WithdrawVerification(Bert);
        var (acceptedNow, verifiedNow) = ledger.Snapshot();
        Assert.True(verifiedNow[Bert].IsWithdrawn);
        Assert.True(verifiedNow[Bert].At > verified[Bert].At);
        Assert.Equal(ContactVerification.Unverified, new DeviceKeyLedger(acceptedNow, verifiedNow).VerificationOf(Bert));
    }

    [Fact]
    public void Every_change_of_the_state_is_told_and_saved()
    {
        var bert = AccountIdentityCrypto.Generate();
        var carla = AccountIdentityCrypto.Generate();
        var ledger = new DeviceKeyLedger();
        ledger.Introduce(Bert, [Device(Bert, bert)]);
        ledger.Introduce(Carla, [Device(Carla, carla)]);
        var saves = 0;
        var told = 0;
        ledger.SnapshotChanged += () => saves++;
        ledger.VerificationChanged += () => told++;

        ledger.MarkVerified(Bert, Pin(bert));
        Assert.Equal((1, 1), (saves, told));
        // Verifying again changes nothing.
        ledger.MarkVerified(Bert, Pin(bert));
        Assert.Equal((1, 1), (saves, told));

        // A change of an unverified account is the notice's business only.
        ledger.Check(Carla, [Device(Carla, AccountIdentityCrypto.Generate())]);
        Assert.Equal(1, told);
        // One of a verified account is told: it is changed now.
        ledger.Check(Bert, [Device(Bert, AccountIdentityCrypto.Generate())]);
        Assert.Equal(2, told);
        Assert.True(ledger.AcceptPending());
        Assert.Equal(3, told);

        ledger.WithdrawVerification(Bert);
        Assert.Equal(4, told);
        Assert.Equal(3, saves);
    }

    [Fact]
    public void A_scanned_code_verifies_only_the_number_this_device_goes_by()
    {
        var annas = AccountIdentityCrypto.Generate().PublicKey;
        var berts = AccountIdentityCrypto.Generate().PublicKey;
        var number = E2eeService.SafetyNumberOf(Anna, annas, Bert, berts);
        // What Bert's device shows for the same whisper.
        var bertsCode = SafetyNumberCode.Encode(Bert, Anna, E2eeService.SafetyNumberOf(Bert, berts, Anna, annas));

        Assert.Equal(SafetyNumberCheck.Verified, E2eeService.JudgeScannedCode(bertsCode, Anna, Bert, number, changePending: false));

        // Bert's device holds another identity for Anna than her own: someone is in between.
        var forged = SafetyNumberCode.Encode(Bert, Anna, E2eeService.SafetyNumberOf(Bert, berts, Anna, AccountIdentityCrypto.Generate().PublicKey));
        Assert.Equal(SafetyNumberCheck.Mismatch, E2eeService.JudgeScannedCode(forged, Anna, Bert, number, changePending: false));

        // The code of Carla's whisper with Bert.
        var carlas = SafetyNumberCode.Encode(Bert, Carla, E2eeService.SafetyNumberOf(Bert, berts, Carla, AccountIdentityCrypto.Generate().PublicKey));
        Assert.Equal(SafetyNumberCheck.OtherConversation, E2eeService.JudgeScannedCode(carlas, Anna, Bert, number, changePending: false));

        Assert.Equal(SafetyNumberCheck.NotACode, E2eeService.JudgeScannedCode("https://example.com", Anna, Bert, number, changePending: false));
        Assert.Equal(SafetyNumberCheck.NotACode, E2eeService.JudgeScannedCode(null, Anna, Bert, number, changePending: false));
        Assert.Equal(SafetyNumberCheck.NotACode, E2eeService.JudgeScannedCode(string.Empty, Anna, Bert, null, changePending: true));
    }

    [Fact]
    public void While_a_change_waits_no_scan_counts_but_whose_code_it_is_still_shows()
    {
        var annas = AccountIdentityCrypto.Generate().PublicKey;
        var berts = AccountIdentityCrypto.Generate().PublicKey;
        var number = E2eeService.SafetyNumberOf(Anna, annas, Bert, berts);
        var bertsCode = SafetyNumberCode.Encode(Bert, Anna, number);
        var forged = SafetyNumberCode.Encode(Bert, Anna, E2eeService.SafetyNumberOf(Bert, AccountIdentityCrypto.Generate().PublicKey, Anna, annas));
        var carlas = SafetyNumberCode.Encode(Bert, Carla, number);

        Assert.Equal(SafetyNumberCheck.ChangePending, E2eeService.JudgeScannedCode(bertsCode, Anna, Bert, number, changePending: true));
        Assert.Equal(SafetyNumberCheck.ChangePending, E2eeService.JudgeScannedCode(forged, Anna, Bert, number, changePending: true));
        Assert.Equal(SafetyNumberCheck.OtherConversation, E2eeService.JudgeScannedCode(carlas, Anna, Bert, number, changePending: true));

        // No number of its own yet (nothing accepted for Bert): nothing to compare with.
        Assert.Equal(SafetyNumberCheck.Outdated, E2eeService.JudgeScannedCode(bertsCode, Anna, Bert, null, changePending: false));
    }

    private static DeviceKeyLedger VerifiedLedger(E2eeKeyPair bert)
    {
        var ledger = new DeviceKeyLedger();
        ledger.Introduce(Bert, [Device(Bert, bert)]);
        Assert.True(ledger.MarkVerified(Bert, Pin(bert)));
        return ledger;
    }

    private static string Pin(E2eeKeyPair identity) => DeviceKeyLedger.IdentityPinOf(identity.PublicKey);

    /// <summary>A device of the account, certified by <paramref name="identity"/>.</summary>
    private static DeviceKeyRef Device(Guid userId, E2eeKeyPair identity)
    {
        var encryption = E2eeCrypto.GenerateKeyPair();
        var signing = E2eeCrypto.GenerateSigningKeyPair();
        var kem = HybridKem.GenerateKemKeyPair();
        var deviceId = Guid.NewGuid();
        return new DeviceKeyRef(
            deviceId,
            encryption.PublicKey,
            signing.PublicKey,
            kem.PublicKey,
            identity.PublicKey,
            AccountIdentityCrypto.CertifyDevice(identity.PrivateKey, userId, deviceId, encryption.PublicKey, signing.PublicKey, kem.PublicKey));
    }
}
