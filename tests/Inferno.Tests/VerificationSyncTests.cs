using System.Text;
using Inferno.Client.Services;
using Inferno.Shared.Crypto;
using Xunit;

namespace Inferno.Tests;

/// <summary>
/// Verifications that follow the account: the document every device of the
/// account merges (newer wins, verifications taken back are kept), and what
/// a verification made on another device does to this device's ledger.
/// </summary>
public sealed class VerificationSyncTests
{
    private static readonly Guid Bert = Guid.Parse("00000000-0000-0000-0000-00000000000b");
    private static readonly Guid Carla = Guid.Parse("00000000-0000-0000-0000-00000000000c");
    private static readonly Guid Dora = Guid.Parse("00000000-0000-0000-0000-00000000000d");
    private static readonly DateTimeOffset Noon = new(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);

    private static readonly string PinA = new('a', 64);
    private static readonly string PinB = new('b', 64);

    [Fact]
    public void The_newer_entry_wins_whichever_it_is()
    {
        var verified = new VerificationEntry(PinA, Noon);
        var takenBack = new VerificationEntry(null, Noon.AddSeconds(1));
        var verifiedAgain = new VerificationEntry(PinB, Noon.AddSeconds(2));

        Assert.Equal(takenBack, VerificationDocument.Newer(verified, takenBack));
        Assert.Equal(takenBack, VerificationDocument.Newer(takenBack, verified));
        Assert.Equal(verifiedAgain, VerificationDocument.Newer(takenBack, verifiedAgain));
        Assert.Equal(verifiedAgain, VerificationDocument.Newer(verifiedAgain, takenBack));

        // The same instant in another offset is the same time.
        var sameInstant = new VerificationEntry(PinB, Noon.ToOffset(TimeSpan.FromHours(2)).AddTicks(1));
        Assert.Equal(sameInstant, VerificationDocument.Newer(verified, sameInstant));
    }

    [Fact]
    public void A_tie_is_decided_alike_on_every_device()
    {
        var verified = new VerificationEntry(PinA, Noon);
        var takenBack = new VerificationEntry(null, Noon);
        var other = new VerificationEntry(PinB, Noon);

        // Taking back wins a tie: the safer of the two.
        Assert.Equal(takenBack, VerificationDocument.Newer(verified, takenBack));
        Assert.Equal(takenBack, VerificationDocument.Newer(takenBack, verified));

        // Of two identities, the ordinally greater one, in either order.
        Assert.Equal(other, VerificationDocument.Newer(verified, other));
        Assert.Equal(other, VerificationDocument.Newer(other, verified));

        // Of the same identity, the ordinally greater accepted one.
        var accepted = new VerificationEntry(PinA, Noon, PinB);
        Assert.Equal(accepted, VerificationDocument.Newer(verified, accepted));
        Assert.Equal(accepted, VerificationDocument.Newer(accepted, verified));
    }

    [Fact]
    public void Merging_gives_the_union_in_any_order_and_merging_again_changes_nothing()
    {
        var random = new Random(4711);
        var users = new[] { Bert, Carla, Dora, Guid.NewGuid(), Guid.NewGuid() };
        Dictionary<Guid, VerificationEntry> Some() => users
            .Where(_ => random.Next(3) > 0)
            .ToDictionary(
                user => user,
                _ => new VerificationEntry(random.Next(3) switch { 0 => null, 1 => PinA, _ => PinB }, Noon.AddSeconds(random.Next(4))));

        for (var round = 0; round < 200; round++)
        {
            var (first, second, third) = (Some(), Some(), Some());
            var merged = VerificationDocument.Merge(first, second);

            Assert.True(VerificationDocument.SameAs(merged, VerificationDocument.Merge(second, first)));
            Assert.True(VerificationDocument.SameAs(
                VerificationDocument.Merge(merged, third),
                VerificationDocument.Merge(first, VerificationDocument.Merge(second, third))));
            Assert.True(VerificationDocument.SameAs(merged, VerificationDocument.Merge(merged, first)));
            Assert.Equal(first.Keys.Union(second.Keys).Order(), merged.Keys.Order());
        }
    }

    [Fact]
    public void Two_devices_that_changed_different_contacts_keep_both_changes()
    {
        var phone = new Dictionary<Guid, VerificationEntry>
        {
            [Bert] = new(PinA, Noon.AddMinutes(5)),
            [Carla] = new(PinB, Noon)
        };
        var tablet = new Dictionary<Guid, VerificationEntry>
        {
            [Carla] = new(null, Noon.AddMinutes(1)),
            [Dora] = new(PinB, Noon.AddMinutes(2))
        };

        var merged = VerificationDocument.Merge(phone, tablet);

        Assert.Equal(PinA, merged[Bert].Pin);
        Assert.True(merged[Carla].IsWithdrawn);
        Assert.Equal(PinB, merged[Dora].Pin);
    }

    [Fact]
    public void The_document_keeps_what_it_holds_and_refuses_anything_else()
    {
        var entries = new Dictionary<Guid, VerificationEntry>
        {
            [Bert] = new(PinA, Noon.AddTicks(1234567).ToOffset(TimeSpan.FromHours(1))),
            [Carla] = new(null, Noon),
            [Dora] = new(PinA, Noon, PinB)
        };

        var json = VerificationDocument.Serialize(entries);
        var read = VerificationDocument.TryParse(json);

        Assert.NotNull(read);
        Assert.True(VerificationDocument.SameAs(entries, read));
        Assert.Contains("\"pin\":null", Encoding.UTF8.GetString(json), StringComparison.Ordinal);
        Assert.Single(read.Values, entry => entry.Accepted is not null);
        Assert.DoesNotContain("\"accepted\":null", Encoding.UTF8.GetString(json), StringComparison.Ordinal);
        Assert.Equal(json, VerificationDocument.Serialize(read));

        Assert.Null(VerificationDocument.TryParse("{\"v\":2,\"contacts\":{}}"u8));
        Assert.Null(VerificationDocument.TryParse("{\"contacts\":{}}"u8));
        Assert.Null(VerificationDocument.TryParse("{\"v\":1}"u8));
        Assert.Null(VerificationDocument.TryParse("not json"u8));
        Assert.Null(VerificationDocument.TryParse(Encoding.UTF8.GetBytes(
            $"{{\"v\":1,\"contacts\":{{\"{Bert}\":{{\"pin\":\"{PinA.ToUpperInvariant()}\",\"at\":\"2026-12-14T12:00:00+00:00\"}}}}}}")));
        Assert.Null(VerificationDocument.TryParse(Encoding.UTF8.GetBytes(
            "{\"v\":1,\"contacts\":{\"" + Bert + "\":{\"pin\":\"abc\",\"at\":\"2026-12-14T12:00:00+00:00\"}}}")));
        Assert.Null(VerificationDocument.TryParse(Encoding.UTF8.GetBytes(
            "{\"v\":1,\"contacts\":{\"" + Guid.Empty + "\":{\"pin\":null,\"at\":\"2026-12-14T12:00:00+00:00\"}}}")));
        Assert.Null(VerificationDocument.TryParse(Encoding.UTF8.GetBytes(
            "{\"v\":1,\"contacts\":{\"bert\":{\"pin\":null,\"at\":\"2026-12-14T12:00:00+00:00\"}}}")));

        // An accepted identity only beside a verification, and never the compared one.
        foreach (var (pin, accepted) in new[] { ("null", $"\"{PinB}\""), ($"\"{PinA}\"", $"\"{PinA}\""), ($"\"{PinA}\"", "\"abc\"") })
        {
            Assert.Null(VerificationDocument.TryParse(Encoding.UTF8.GetBytes(
                $"{{\"v\":1,\"contacts\":{{\"{Bert}\":{{\"pin\":{pin},\"at\":\"2026-12-14T12:00:00+00:00\",\"accepted\":{accepted}}}}}}}")));
        }
    }

    [Fact]
    public void A_document_with_too_many_contacts_drops_the_oldest_verifications_taken_back_first()
    {
        var entries = new Dictionary<Guid, VerificationEntry>();
        for (var index = 0; index < 6; index++)
        {
            entries[Guid.NewGuid()] = new VerificationEntry(index % 2 == 0 ? PinA : null, Noon.AddMinutes(index));
        }

        var fitted = VerificationDocument.Fit(entries, maxContacts: 4);

        Assert.Equal(4, fitted.Count);
        Assert.Equal(3, fitted.Values.Count(entry => !entry.IsWithdrawn));
        var keptBack = Assert.Single(fitted.Values, entry => entry.IsWithdrawn);
        Assert.Equal(Noon.AddMinutes(5), keptBack.At);
        Assert.Equal(6, entries.Count);
        Assert.Equal(6, VerificationDocument.Fit(entries, maxContacts: 6).Count);

        // The largest document fits into a vault record.
        var largest = Enumerable.Range(0, VerificationDocument.MaxContacts)
            .ToDictionary(_ => Guid.NewGuid(), index => new VerificationEntry(PinA, DateTimeOffset.MaxValue.AddDays(-index), PinB));
        Assert.True(VerificationDocument.Serialize(largest).Length <= AccountVaultCrypto.MaxRecordPlaintextLength);
    }

    [Fact]
    public void Taking_back_is_kept_and_unverified_and_a_later_decision_wins_whatever_the_clock_says()
    {
        var bert = AccountIdentityCrypto.Generate();
        var ledger = new DeviceKeyLedger { Clock = () => Noon };
        ledger.Introduce(Bert, [Device(Bert, bert)]);
        Assert.True(ledger.MarkVerified(Bert, Pin(bert)));
        var verified = ledger.Verifications()[Bert];

        // This device's clock went back; taking back still comes after.
        ledger.Clock = () => Noon.AddHours(-1);
        Assert.True(ledger.WithdrawVerification(Bert));
        var takenBack = ledger.Verifications()[Bert];
        Assert.True(takenBack.IsWithdrawn);
        Assert.True(takenBack.At > verified.At);
        Assert.Equal(ContactVerification.Unverified, ledger.VerificationOf(Bert));

        Assert.True(ledger.MarkVerified(Bert, Pin(bert)));
        Assert.True(ledger.Verifications()[Bert].At > takenBack.At);
        Assert.Equal(ContactVerification.Verified, ledger.VerificationOf(Bert));
    }

    [Fact]
    public void What_another_device_verified_or_took_back_shows_here_and_is_told_once()
    {
        var bert = AccountIdentityCrypto.Generate();
        var ledger = new DeviceKeyLedger { Clock = () => Noon };
        ledger.Introduce(Bert, [Device(Bert, bert)]);
        var told = 0;
        var saves = 0;
        ledger.VerificationChanged += () => told++;
        ledger.SnapshotChanged += () => saves++;

        var merge = ledger.MergeVerifications(new Dictionary<Guid, VerificationEntry> { [Bert] = new(Pin(bert), Noon) });
        Assert.Equal([Bert], merge.Changed);
        Assert.Empty(merge.Accepted);
        Assert.Equal(ContactVerification.Verified, ledger.VerificationOf(Bert));
        Assert.Equal((1, 1), (told, saves));

        // The same again, or something older, changes nothing.
        Assert.Empty(ledger.MergeVerifications(new Dictionary<Guid, VerificationEntry> { [Bert] = new(Pin(bert), Noon) }).Changed);
        Assert.Empty(ledger.MergeVerifications(new Dictionary<Guid, VerificationEntry> { [Bert] = new(null, Noon.AddDays(-1)) }).Changed);
        Assert.Equal((1, 1), (told, saves));

        // Taken back on the other device later.
        ledger.MergeVerifications(new Dictionary<Guid, VerificationEntry> { [Bert] = new(null, Noon.AddMinutes(1)) });
        Assert.Equal(ContactVerification.Unverified, ledger.VerificationOf(Bert));
        Assert.Equal((2, 2), (told, saves));

        // A contact this device has not looked at yet counts as verified:
        // the first look takes exactly that identity.
        var carla = AccountIdentityCrypto.Generate();
        ledger.MergeVerifications(new Dictionary<Guid, VerificationEntry> { [Carla] = new(Pin(carla), Noon) });
        Assert.False(ledger.IsKnown(Carla));
        Assert.Equal(ContactVerification.Verified, ledger.VerificationOf(Carla));
        ledger.Introduce(Carla, [Device(Carla, carla)]);
        Assert.Equal(Pin(carla), ledger.PinnedIdentity(Carla));
        Assert.Empty(ledger.PendingUsers);
        Assert.Equal(ContactVerification.Verified, ledger.VerificationOf(Carla));
    }

    [Fact]
    public void A_change_verified_on_another_device_is_accepted_for_that_account_only()
    {
        var bert = AccountIdentityCrypto.Generate();
        var carla = AccountIdentityCrypto.Generate();
        var ledger = new DeviceKeyLedger();
        ledger.Introduce(Bert, [Device(Bert, bert)]);
        ledger.Introduce(Carla, [Device(Carla, carla)]);

        // Both changed their identity; neither change is accepted here.
        var bertsNew = AccountIdentityCrypto.Generate();
        var carlasNew = AccountIdentityCrypto.Generate();
        Assert.False(ledger.Check(Bert, [Device(Bert, bertsNew)]));
        Assert.False(ledger.Check(Carla, [Device(Carla, carlasNew)]));
        var pendingTold = 0;
        ledger.PendingChanged += () => pendingTold++;

        // The owner compared Bert's new number on another device.
        var merge = ledger.MergeVerifications(new Dictionary<Guid, VerificationEntry> { [Bert] = new(Pin(bertsNew), Noon) });

        Assert.Equal([Bert], merge.Accepted);
        Assert.Equal(Pin(bertsNew), ledger.PinnedIdentity(Bert));
        Assert.Null(ledger.PendingIdentity(Bert));
        Assert.True(ledger.Check(Bert, [Device(Bert, bertsNew)]));
        Assert.Equal(ContactVerification.Verified, ledger.VerificationOf(Bert));
        Assert.Equal(1, pendingTold);

        // Carla's change still waits for the owner.
        Assert.Equal([Carla], ledger.PendingUsers);
        Assert.Equal(Pin(carla), ledger.PinnedIdentity(Carla));
        Assert.False(ledger.Check(Carla, [Device(Carla, carlasNew)]));
    }

    [Fact]
    public void A_change_accepted_without_comparing_follows_the_account_and_keeps_the_contact_changed()
    {
        var berts = AccountIdentityCrypto.Generate();
        var bertsNew = AccountIdentityCrypto.Generate();
        var phone = new DeviceKeyLedger { Clock = () => Noon };
        phone.Introduce(Bert, [Device(Bert, berts)]);
        Assert.True(phone.MarkVerified(Bert, Pin(berts)));
        var verified = phone.Verifications()[Bert];

        // Bert's identity changed; the owner accepts it on the phone
        // without comparing the new number.
        Assert.False(phone.Check(Bert, [Device(Bert, bertsNew)]));
        Assert.True(phone.AcceptPending());
        var accepted = phone.Verifications()[Bert];
        Assert.Equal(Pin(berts), accepted.Pin);
        Assert.Equal(Pin(bertsNew), accepted.Accepted);
        Assert.True(accepted.At > verified.At);
        Assert.Equal(ContactVerification.Changed, phone.VerificationOf(Bert));

        // The laptop went by the compared identity: it takes the accepted one.
        var laptop = new DeviceKeyLedger();
        laptop.Introduce(Bert, [Device(Bert, berts)]);
        laptop.MergeVerifications(new Dictionary<Guid, VerificationEntry> { [Bert] = verified });
        Assert.Equal(ContactVerification.Verified, laptop.VerificationOf(Bert));
        Assert.Equal([Bert], laptop.MergeVerifications(phone.Verifications()).Accepted);
        Assert.Equal(Pin(bertsNew), laptop.PinnedIdentity(Bert));
        Assert.True(laptop.Check(Bert, [Device(Bert, bertsNew)]));
        Assert.Equal(ContactVerification.Changed, laptop.VerificationOf(Bert));

        // A new device goes by the accepted identity from its first look:
        // a server that names the compared one again names a change.
        var tablet = new DeviceKeyLedger();
        tablet.MergeVerifications(phone.Verifications());
        Assert.Equal(ContactVerification.Changed, tablet.VerificationOf(Bert));
        tablet.Introduce(Bert, [Device(Bert, berts)]);
        Assert.Equal(Pin(bertsNew), tablet.PinnedIdentity(Bert));
        Assert.Equal(Pin(berts), tablet.PendingIdentity(Bert));
        var other = new DeviceKeyLedger();
        other.MergeVerifications(phone.Verifications());
        other.Introduce(Bert, [Device(Bert, bertsNew)]);
        Assert.Empty(other.PendingUsers);
        Assert.Equal(ContactVerification.Changed, other.VerificationOf(Bert));

        // Comparing the new number ends it, on every device.
        Assert.True(phone.MarkVerified(Bert, Pin(bertsNew)));
        var compared = phone.Verifications()[Bert];
        Assert.Equal((Pin(bertsNew), (string?)null), (compared.Pin, compared.Accepted));
        Assert.True(compared.At > accepted.At);
        laptop.MergeVerifications(phone.Verifications());
        Assert.Equal(ContactVerification.Verified, laptop.VerificationOf(Bert));

        // Should the compared identity come back and be accepted, the
        // contact is verified again, and the entry says so.
        var back = new DeviceKeyLedger { Clock = () => Noon };
        back.Introduce(Bert, [Device(Bert, berts)]);
        Assert.True(back.MarkVerified(Bert, Pin(berts)));
        Assert.False(back.Check(Bert, [Device(Bert, bertsNew)]));
        Assert.True(back.AcceptPending());
        Assert.False(back.Check(Bert, [Device(Bert, berts)]));
        Assert.True(back.AcceptPending());
        Assert.Null(back.Verifications()[Bert].Accepted);
        Assert.Equal(ContactVerification.Verified, back.VerificationOf(Bert));
    }

    [Fact]
    public void A_verification_from_another_device_replaces_an_identity_this_device_took_on_trust()
    {
        // This device met Bert under an identity the server named, then the
        // owner compared another one with Bert on another device.
        var servers = AccountIdentityCrypto.Generate();
        var berts = AccountIdentityCrypto.Generate();
        var ledger = new DeviceKeyLedger();
        ledger.Introduce(Bert, [Device(Bert, servers)]);

        var merge = ledger.MergeVerifications(new Dictionary<Guid, VerificationEntry> { [Bert] = new(Pin(berts), Noon) });

        Assert.Equal([Bert], merge.Accepted);
        Assert.Equal(Pin(berts), ledger.PinnedIdentity(Bert));
        // Devices under the server's identity get nothing from now on.
        Assert.False(ledger.Check(Bert, [Device(Bert, servers)]));
        Assert.Equal(Pin(servers), ledger.PendingIdentity(Bert));
        Assert.Equal(ContactVerification.Changed, ledger.VerificationOf(Bert));
        Assert.True(ledger.Check(Bert, [Device(Bert, berts)]));

        // A verification taken back elsewhere accepts nothing.
        var other = new DeviceKeyLedger();
        other.Introduce(Bert, [Device(Bert, servers)]);
        Assert.Empty(other.MergeVerifications(new Dictionary<Guid, VerificationEntry> { [Bert] = new(null, Noon) }).Accepted);
        Assert.Equal(Pin(servers), other.PinnedIdentity(Bert));
    }

    [Fact]
    public void On_the_first_look_another_identity_than_the_verified_one_is_not_taken_on_trust()
    {
        var berts = AccountIdentityCrypto.Generate();
        var servers = AccountIdentityCrypto.Generate();
        var ledger = new DeviceKeyLedger();
        ledger.MergeVerifications(new Dictionary<Guid, VerificationEntry> { [Bert] = new(Pin(berts), Noon) });
        var pendingTold = 0;
        var verificationTold = 0;
        ledger.PendingChanged += () => pendingTold++;
        ledger.VerificationChanged += () => verificationTold++;

        var underServers = Device(Bert, servers);
        ledger.Introduce(Bert, [underServers]);

        // Nothing goes to the server's identity until the owner decides.
        Assert.Equal(Pin(berts), ledger.PinnedIdentity(Bert));
        Assert.Equal(Pin(servers), ledger.PendingIdentity(Bert));
        Assert.Equal([Bert], ledger.PendingUsers);
        Assert.False(ledger.Check(Bert, [underServers]));
        Assert.Equal(SenderStatus.IdentityChanged, ledger.JudgeSender(Bert, underServers, [underServers]));
        Assert.Equal(ContactVerification.Changed, ledger.VerificationOf(Bert));
        Assert.Equal((1, 1), (pendingTold, verificationTold));

        // Accepting it is the owner's call, and it is not verified by that.
        Assert.True(ledger.AcceptPending());
        Assert.True(ledger.Check(Bert, [underServers]));
        Assert.Equal(ContactVerification.Changed, ledger.VerificationOf(Bert));

        // Without a verification, the first look takes the server's identity.
        var fresh = new DeviceKeyLedger();
        fresh.Introduce(Bert, [Device(Bert, servers)]);
        Assert.Equal(Pin(servers), fresh.PinnedIdentity(Bert));
        Assert.Empty(fresh.PendingUsers);

        // Nor does a verification that was taken back hold anything up.
        var withdrawn = new DeviceKeyLedger();
        withdrawn.MergeVerifications(new Dictionary<Guid, VerificationEntry> { [Bert] = new(null, Noon) });
        withdrawn.Introduce(Bert, [Device(Bert, servers)]);
        Assert.Equal(Pin(servers), withdrawn.PinnedIdentity(Bert));
        Assert.Empty(withdrawn.PendingUsers);
        Assert.Equal(ContactVerification.Unverified, withdrawn.VerificationOf(Bert));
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
