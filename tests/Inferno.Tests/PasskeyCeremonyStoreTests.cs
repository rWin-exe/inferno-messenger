using Inferno.Server.Auth;
using Xunit;

namespace Inferno.Tests;

public sealed class PasskeyCeremonyStoreTests
{
    [Fact]
    public void Ceremony_RequiresMatchingPollSecret_AndIsConsumedOnce()
    {
        var store = new PasskeyCeremonyStore(TimeProvider.System);
        var (ceremony, secret) = store.Create(
            PasskeyCeremonyType.Register,
            Guid.NewGuid(),
            "tester",
            "{}",
            "Test");

        Assert.True(store.ValidatePollSecret(ceremony, secret));
        Assert.False(store.ValidatePollSecret(ceremony, "wrong"));
        Assert.Equal(ceremony.Id, store.Get(ceremony.Id)?.Id);

        ceremony.Complete("done");
        var status = store.ToStatus(ceremony, consume: true);
        Assert.Equal("completed", status.State);
        Assert.Null(store.Get(ceremony.Id));
    }

    [Fact]
    public void Only_one_completion_attempt_can_claim_a_ceremony()
    {
        var store = new PasskeyCeremonyStore(TimeProvider.System);
        var (ceremony, _) = store.Create(PasskeyCeremonyType.Login, Guid.NewGuid(), "tester", "{}");

        var winners = 0;
        Parallel.For(0, 64, _ =>
        {
            if (ceremony.TryBeginVerification())
            {
                Interlocked.Increment(ref winners);
            }
        });

        Assert.Equal(1, winners);
        Assert.Equal(PasskeyCeremonyState.Verifying, ceremony.State);
        // Still in progress: a poll reports "pending" and keeps the ceremony.
        Assert.Equal("pending", store.ToStatus(ceremony, consume: ceremony.IsFinished).State);
        Assert.NotNull(store.Get(ceremony.Id));
    }

    [Fact]
    public void A_finished_ceremony_hands_out_its_session_only_once()
    {
        var store = new PasskeyCeremonyStore(TimeProvider.System);
        var (ceremony, _) = store.Create(PasskeyCeremonyType.Login, Guid.NewGuid(), "tester", "{}");
        Assert.True(ceremony.TryBeginVerification());
        var auth = new Inferno.Shared.Contracts.AuthResponse(
            "access",
            DateTimeOffset.UtcNow.AddMinutes(15),
            "refresh",
            DateTimeOffset.UtcNow.AddDays(30),
            new Inferno.Shared.Contracts.UserDto(
                Guid.NewGuid(), "tester", "Tester", "member", "#ffffff", string.Empty, DateTimeOffset.UtcNow, false),
            Guid.NewGuid());
        ceremony.Complete("ok", auth: auth);

        var first = store.ToStatus(ceremony, consume: true);
        var second = store.ToStatus(ceremony, consume: true);

        Assert.Equal("completed", first.State);
        Assert.Same(auth, first.Auth);
        Assert.Equal("failed", second.State);
        Assert.Null(second.Auth);
    }

    [Fact]
    public void LoginCeremony_CarriesTypeAndSecret()
    {
        var store = new PasskeyCeremonyStore(TimeProvider.System);
        var (ceremony, secret) = store.Create(
            PasskeyCeremonyType.Login,
            Guid.NewGuid(),
            "tester",
            "{}");
        Assert.Equal(PasskeyCeremonyType.Login, ceremony.Type);
        Assert.True(store.ValidatePollSecret(ceremony, secret));
        Assert.Equal("pending", store.ToStatus(ceremony).State);
    }

    [Theory]
    [InlineData("123456", "123456")]
    [InlineData(" 123 456 ", "123456")]
    [InlineData("123-456", "123456")]
    [InlineData("12345", null)]
    [InlineData("1234567", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void Handoff_codes_accept_separators_but_exactly_six_digits(string? typed, string? expected)
    {
        Assert.Equal(expected, PasskeyCeremonyStore.NormalizeHandoffCode(typed));
    }

    [Fact]
    public void A_verified_sign_in_waits_for_the_code_and_counts_wrong_ones()
    {
        var store = new PasskeyCeremonyStore(TimeProvider.System);
        var (ceremony, _) = store.Create(PasskeyCeremonyType.Login, Guid.NewGuid(), "tester", "{}");
        Assert.Equal(PasskeyClaimResult.NotAwaiting, ceremony.TryClaim("123456", 3));

        Assert.True(ceremony.TryBeginVerification());
        ceremony.AwaitHandoff(PasskeyCeremonyStore.HashHandoffCode("123456"), "code", Guid.NewGuid(), [1, 2, 3]);
        var status = store.ToStatus(ceremony, consume: ceremony.IsFinished);
        Assert.Equal("confirm", status.State);
        Assert.Null(status.Auth);

        Assert.Equal(PasskeyClaimResult.WrongCode, ceremony.TryClaim("654321", 3));
        Assert.Equal(PasskeyClaimResult.WrongCode, ceremony.TryClaim("nope", 3));
        Assert.Equal(PasskeyClaimResult.Exhausted, ceremony.TryClaim("654321", 3));
        Assert.Equal(PasskeyCeremonyState.Failed, ceremony.State);
        Assert.Equal(PasskeyClaimResult.NotAwaiting, ceremony.TryClaim("123456", 3));
    }

    [Fact]
    public void Concurrent_claims_with_the_right_code_succeed_once()
    {
        var store = new PasskeyCeremonyStore(TimeProvider.System);
        var (ceremony, _) = store.Create(PasskeyCeremonyType.Login, Guid.NewGuid(), "tester", "{}");
        Assert.True(ceremony.TryBeginVerification());
        ceremony.AwaitHandoff(PasskeyCeremonyStore.HashHandoffCode("123456"), "code", Guid.NewGuid(), [1, 2, 3]);

        var results = new System.Collections.Concurrent.ConcurrentBag<PasskeyClaimResult>();
        Parallel.For(0, 16, _ => results.Add(ceremony.TryClaim("123456", 5)));

        Assert.Single(results, result => result == PasskeyClaimResult.Claimed);
    }

    [Fact]
    public void One_account_cannot_fill_the_store_with_unfinished_ceremonies()
    {
        var store = new PasskeyCeremonyStore(TimeProvider.System);
        var victim = Guid.NewGuid();
        var other = Guid.NewGuid();
        var (others, _) = store.Create(PasskeyCeremonyType.Login, other, "other", "{}");

        // Anyone can start sign-in ceremonies for an account that has a
        // passkey. The oldest ones of that account give way.
        var started = Enumerable.Range(0, PasskeyCeremonyStore.MaxPendingPerAccount * 4)
            .Select(_ => store.Create(PasskeyCeremonyType.Login, victim, "victim", "{}").Ceremony)
            .ToArray();

        Assert.Equal(PasskeyCeremonyStore.MaxPendingPerAccount + 1, store.Count);
        Assert.Null(store.Get(started[0].Id));
        Assert.NotNull(store.Get(started[^1].Id));
        Assert.NotNull(store.Get(others.Id));

        // A registration of the same account is counted separately.
        var (registration, _) = store.Create(PasskeyCeremonyType.Register, victim, "victim", "{}", "Key", [1, 2, 3]);
        Assert.NotNull(store.Get(registration.Id));
        Assert.Equal([1, 2, 3], registration.CredentialStamp);
    }

    [Fact]
    public void An_expired_ceremony_is_gone_when_it_is_looked_up()
    {
        var clock = new TestClock(DateTimeOffset.Parse("2026-11-23T10:00:00Z"));
        var store = new PasskeyCeremonyStore(clock);
        var (ceremony, _) = store.Create(PasskeyCeremonyType.Login, Guid.NewGuid(), "tester", "{}");

        clock.Advance(TimeSpan.FromMinutes(4));
        Assert.NotNull(store.Get(ceremony.Id));

        clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Null(store.Get(ceremony.Id));
        Assert.Equal(0, store.Count);
    }
}
