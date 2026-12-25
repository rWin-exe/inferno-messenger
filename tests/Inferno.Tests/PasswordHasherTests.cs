using Inferno.Server.Auth;
using Xunit;

namespace Inferno.Tests;

public sealed class PasswordHasherTests
{
    [Fact]
    public void HashAndVerify_Work()
    {
        var hasher = new Argon2PasswordHasher();
        var hash = hasher.Hash("correct horse battery staple");

        Assert.StartsWith("$argon2id$v=19$", hash, StringComparison.Ordinal);
        Assert.Equal(
            PasswordVerificationResult.Success,
            hasher.Verify("correct horse battery staple", hash));
        Assert.Equal(
            PasswordVerificationResult.Failed,
            hasher.Verify("wrong password", hash));
    }

    [Fact]
    public void Hash_IsSalted()
    {
        var hasher = new Argon2PasswordHasher();
        var first = hasher.Hash("same-password");
        var second = hasher.Hash("same-password");
        Assert.NotEqual(first, second);
    }

    [Fact]
    public void Verify_RejectsMalformedHashes()
    {
        var hasher = new Argon2PasswordHasher();
        Assert.Equal(PasswordVerificationResult.Failed, hasher.Verify("x", "not-a-hash"));
        Assert.Equal(PasswordVerificationResult.Failed, hasher.Verify("x", "$argon2id$v=19$m=1,t=1,p=1$bad$bad"));
    }

    [Fact]
    public void DummyHash_DoesNotMatchRandomPassword()
    {
        var hasher = new Argon2PasswordHasher();
        Assert.Equal(PasswordVerificationResult.Failed, hasher.Verify("whatever", hasher.DummyHash));
    }

    [Fact]
    public async Task The_asynchronous_methods_agree_with_the_synchronous_ones()
    {
        var hasher = new Argon2PasswordHasher();
        var hash = await hasher.HashAsync("correct horse battery staple", CancellationToken.None);

        Assert.Equal(PasswordVerificationResult.Success, hasher.Verify("correct horse battery staple", hash));
        Assert.Equal(
            PasswordVerificationResult.Success,
            await hasher.VerifyAsync("correct horse battery staple", hasher.Hash("correct horse battery staple"), CancellationToken.None));
        Assert.Equal(
            PasswordVerificationResult.Failed,
            await hasher.VerifyAsync("wrong password", hash, CancellationToken.None));
        Assert.Equal(
            PasswordVerificationResult.Failed,
            await hasher.VerifyAsync("x", "not-a-hash", CancellationToken.None));
    }

    [Fact]
    public async Task Hashes_beyond_the_configured_number_wait_and_are_turned_away_when_no_slot_frees_up()
    {
        // One slot and next to no patience: of several hashes started
        // together, only the first runs; the others must not pile up 64 MiB
        // each (the bound exists for exactly that).
        var hasher = new Argon2PasswordHasher(maxConcurrentHashes: 1, queueTime: TimeSpan.FromMilliseconds(1));

        var attempts = Enumerable.Range(0, 6)
            .Select(_ => hasher.HashAsync("some password", CancellationToken.None))
            .ToArray();
        var outcomes = await Task.WhenAll(attempts.Select(async attempt =>
        {
            try
            {
                await attempt;
                return "hashed";
            }
            catch (AuthException exception)
            {
                Assert.Equal(503, exception.StatusCode);
                return exception.Code;
            }
        }));

        Assert.Contains("hashed", outcomes);
        Assert.Contains("server_busy", outcomes);

        // The slot is free again afterwards.
        Assert.StartsWith("$argon2id$", await hasher.HashAsync("some password", CancellationToken.None), StringComparison.Ordinal);
    }
}
