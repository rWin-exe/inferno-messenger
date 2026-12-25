using Inferno.Shared;
using Inferno.Shared.Crypto;
using Xunit;

namespace Inferno.Tests;

public sealed class DisappearingTimerTests
{
    private static readonly E2eeKeyPair Anna = AccountIdentityCrypto.Generate();

    [Fact]
    public void A_timer_is_valid_only_for_its_conversation_kind_member_and_value()
    {
        var conversation = Guid.NewGuid();
        var anna = Guid.NewGuid();
        var setAt = DateTimeOffset.Parse("2026-12-09T20:00:00.1234567Z");
        var timer = DisappearingTimerCrypto.Sign(Anna.PrivateKey, conversation, isWhisper: true, anna, 3600, setAt);

        // Signed at millisecond precision, as it travels.
        Assert.Equal(setAt.ToUnixTimeMilliseconds(), timer.SetAt.ToUnixTimeMilliseconds());
        Assert.Equal(0, timer.SetAt.Ticks % TimeSpan.TicksPerMillisecond);
        Assert.True(DisappearingTimerCrypto.Verify(Anna.PublicKey, conversation, true, timer));

        Assert.False(DisappearingTimerCrypto.Verify(Anna.PublicKey, Guid.NewGuid(), true, timer));
        Assert.False(DisappearingTimerCrypto.Verify(Anna.PublicKey, conversation, false, timer));
        Assert.False(DisappearingTimerCrypto.Verify(Anna.PublicKey, conversation, true, timer with { Seconds = 0 }));
        Assert.False(DisappearingTimerCrypto.Verify(Anna.PublicKey, conversation, true, timer with { SetByUserId = Guid.NewGuid() }));
        Assert.False(DisappearingTimerCrypto.Verify(Anna.PublicKey, conversation, true, timer with { SetAt = timer.SetAt.AddMilliseconds(1) }));
        Assert.False(DisappearingTimerCrypto.Verify(AccountIdentityCrypto.Generate().PublicKey, conversation, true, timer));
        Assert.False(DisappearingTimerCrypto.Verify(Anna.PublicKey, conversation, true, null));
    }

    [Fact]
    public void Only_the_offered_timers_can_be_signed()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            DisappearingTimerCrypto.Sign(Anna.PrivateKey, Guid.NewGuid(), true, Guid.NewGuid(), 42, DateTimeOffset.UtcNow));

        var off = DisappearingTimerCrypto.Sign(Anna.PrivateKey, Guid.NewGuid(), false, Guid.NewGuid(), InfernoDisappearing.Off, DateTimeOffset.UtcNow);
        Assert.Equal(0, off.Seconds);
    }

    [Fact]
    public void Expiry_and_key_lifetime_follow_the_timer()
    {
        var sent = DateTimeOffset.Parse("2026-12-09T20:00:00Z");
        Assert.Null(InfernoDisappearing.ExpiresAt(sent, InfernoDisappearing.Off));
        Assert.Equal(sent.AddHours(1), InfernoDisappearing.ExpiresAt(sent, 3600));

        Assert.Equal(TimeSpan.FromMinutes(5), InfernoDisappearing.KeyLifetime(300));
        Assert.Equal(TimeSpan.FromDays(1), InfernoDisappearing.KeyLifetime(7 * 24 * 3600));
        Assert.True(InfernoDisappearing.Choices.All(InfernoDisappearing.IsAllowed));
    }

    [Fact]
    public void An_ephemeral_key_opens_only_as_ephemeral()
    {
        var root = E2eeV2Crypto.NewChainKey();
        var ecdh = E2eeCrypto.GenerateKeyPair();
        var kem = HybridKem.GenerateKemKeyPair();
        var ordinary = new E2eeSenderKeyContext(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "whisper");
        var ephemeral = ordinary with { Kind = E2eeV2Crypto.EphemeralKind("whisper") };
        var device = Guid.NewGuid();

        var share = E2eeV2Crypto.WrapSenderKey(root, ephemeral, device, new HybridRecipient(ecdh.PublicKey, kem.PublicKey));

        Assert.True(E2eeV2Crypto.IsEphemeralKind(ephemeral.Kind));
        Assert.False(E2eeV2Crypto.IsEphemeralKind(ordinary.Kind));
        Assert.Equal(root, E2eeV2Crypto.TryUnwrapSenderKey(share, ephemeral, device, new HybridKeys(ecdh.PrivateKey, kem.PrivateKey)));
        Assert.Null(E2eeV2Crypto.TryUnwrapSenderKey(share, ordinary, device, new HybridKeys(ecdh.PrivateKey, kem.PrivateKey)));
    }
}
