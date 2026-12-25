using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using OtpNet;
using Inferno.Server.Auth;
using Inferno.Server.Data;
using Inferno.Shared;
using Xunit;

namespace Inferno.Tests;

public sealed class TwoFactorServiceTests : IDisposable
{
    private readonly SqliteTestFactory _factory = new();
    private readonly Argon2PasswordHasher _hasher = new();
    private readonly RecoveryCodeHasher _recoveryCodes = new(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
    private readonly Guid _userId = Guid.NewGuid();
    private const string Password = "two-factor-password-2026";

    public TwoFactorServiceTests()
    {
        using var db = _factory.CreateDbContext();
        db.Users.Add(new User
        {
            Id = _userId,
            Username = "totp",
            DisplayName = "Totp",
            PasswordHash = _hasher.Hash(Password),
            Role = InfernoRoles.Member,
            Accent = "#F2A65A",
            Status = string.Empty,
            CreatedAt = DateTimeOffset.UtcNow,
            LastSeenAt = DateTimeOffset.UtcNow
        });
        db.SaveChanges();
    }

    [Fact]
    public async Task A_temporary_password_cannot_add_a_second_factor()
    {
        await using (var db = _factory.CreateDbContext())
        {
            var user = await db.Users.FirstAsync(item => item.Id == _userId);
            user.MustChangePassword = true;
            await db.SaveChangesAsync();
        }

        var refused = await Assert.ThrowsAsync<AuthException>(() =>
            CreateService().SetupAsync(_userId, Password, CancellationToken.None));

        Assert.Equal("password_change_required", refused.Code);
    }

    [Fact]
    public async Task SetupAndEnable_RequireValidCode_AndRecoveryWorksOnce()
    {
        var service = CreateService();
        var setup = await service.SetupAsync(_userId, Password, CancellationToken.None);
        Assert.False(string.IsNullOrWhiteSpace(setup.Secret));
        Assert.StartsWith("otpauth://totp/", setup.OtpAuthUri, StringComparison.Ordinal);

        var totp = new Totp(Base32Encoding.ToBytes(setup.Secret));
        var enableCode = totp.ComputeTotp();
        var recoveryCodes = await service.EnableAsync(_userId, enableCode, CancellationToken.None);
        Assert.Equal(8, recoveryCodes.Count);

        await using var db = _factory.CreateDbContext();
        var user = await db.Users.AsNoTracking().FirstAsync(item => item.Id == _userId);
        Assert.True(user.TotpEnabledAt is not null);

        var recoveryCode = recoveryCodes[0];
        Assert.True(await service.VerifyLoginAsync(user, recoveryCode, CancellationToken.None));
        Assert.False(await service.VerifyLoginAsync(user, recoveryCode, CancellationToken.None));
    }

    [Fact]
    public async Task Concurrent_Logins_Cannot_Use_The_Same_Code_Twice()
    {
        var service = CreateService();
        var setup = await service.SetupAsync(_userId, Password, CancellationToken.None);
        var totp = new Totp(Base32Encoding.ToBytes(setup.Secret));
        var recoveryCodes = await service.EnableAsync(_userId, totp.ComputeTotp(), CancellationToken.None);

        // Reset the replay marker so the current step is usable once more.
        await using (var db = _factory.CreateDbContext())
        {
            await db.Users.Where(item => item.Id == _userId)
                .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.TotpLastUsedStep, (long?)null));
        }

        await using var read = _factory.CreateDbContext();
        var user = await read.Users.AsNoTracking().FirstAsync(item => item.Id == _userId);
        var code = totp.ComputeTotp();

        var totpResults = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ =>
            Task.Run(() => service.VerifyLoginAsync(user, code, CancellationToken.None))));
        Assert.Equal(1, totpResults.Count(result => result));

        var recoveryResults = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ =>
            Task.Run(() => service.VerifyLoginAsync(user, recoveryCodes[2], CancellationToken.None))));
        Assert.Equal(1, recoveryResults.Count(result => result));
    }

    [Fact]
    public async Task Repeated_Wrong_Codes_Lock_The_Account_For_A_While()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var service = CreateService(clock);
        var setup = await service.SetupAsync(_userId, Password, CancellationToken.None);
        var totp = new Totp(Base32Encoding.ToBytes(setup.Secret));
        await service.EnableAsync(_userId, totp.ComputeTotp(clock.GetUtcNow().UtcDateTime), CancellationToken.None);
        await using var read = _factory.CreateDbContext();
        var user = await read.Users.AsNoTracking().FirstAsync(item => item.Id == _userId);

        for (var attempt = 0; attempt < TwoFactorService.MaxFailedLoginCodes; attempt++)
        {
            Assert.False(await service.VerifyLoginAsync(user, "000000", CancellationToken.None));
        }

        // Even the right code is refused while locked.
        clock.Advance(TimeSpan.FromSeconds(60));
        var locked = await Assert.ThrowsAsync<AuthException>(() => service.VerifyLoginAsync(
            user,
            totp.ComputeTotp(clock.GetUtcNow().UtcDateTime),
            CancellationToken.None));
        Assert.Equal("totp_locked", locked.Code);

        clock.Advance(TwoFactorService.FailedLoginLockout);
        Assert.True(await service.VerifyLoginAsync(
            user,
            totp.ComputeTotp(clock.GetUtcNow().UtcDateTime),
            CancellationToken.None));
    }

    [Fact]
    public async Task Recovery_Codes_Are_Stored_Keyed_And_Work_Once()
    {
        var service = CreateService();
        var setup = await service.SetupAsync(_userId, Password, CancellationToken.None);
        var totp = new Totp(Base32Encoding.ToBytes(setup.Secret));
        var codes = await service.EnableAsync(_userId, totp.ComputeTotp(), CancellationToken.None);

        await using (var db = _factory.CreateDbContext())
        {
            // A database copy alone does not reveal which hash belongs to a
            // code: no row holds a plain SHA-256 of one.
            var stored = await db.RecoveryCodes.Select(item => item.CodeHash).ToListAsync();
            var plain = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(codes[0]));
            Assert.DoesNotContain(stored, hash => hash.SequenceEqual(plain));
            Assert.Contains(stored, hash => hash.SequenceEqual(_recoveryCodes.Hash(codes[0])));
        }

        await using var read = _factory.CreateDbContext();
        var user = await read.Users.AsNoTracking().FirstAsync(item => item.Id == _userId);
        // Typed without dash and in lower case.
        Assert.True(await service.VerifyLoginAsync(user, codes[0].Replace("-", string.Empty).ToLowerInvariant(), CancellationToken.None));
        Assert.False(await service.VerifyLoginAsync(user, codes[0], CancellationToken.None));
    }

    [Fact]
    public async Task Disable_ClearsSecretAndCodes()
    {
        var service = CreateService();
        var setup = await service.SetupAsync(_userId, Password, CancellationToken.None);
        var totp = new Totp(Base32Encoding.ToBytes(setup.Secret));
        var codes = await service.EnableAsync(_userId, totp.ComputeTotp(), CancellationToken.None);

        await service.DisableAsync(_userId, Password, codes[1], CancellationToken.None);

        await using var db = _factory.CreateDbContext();
        var user = await db.Users.AsNoTracking().FirstAsync(item => item.Id == _userId);
        Assert.Null(user.TotpEnabledAt);
        Assert.Null(user.TotpSecret);
        Assert.Empty(await db.RecoveryCodes.Where(item => item.UserId == _userId).ToListAsync());
    }

    [Fact]
    public async Task Disable_Cannot_Be_Used_To_Guess_Codes_Without_Limit()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var service = CreateService(clock);
        var setup = await service.SetupAsync(_userId, Password, CancellationToken.None);
        var totp = new Totp(Base32Encoding.ToBytes(setup.Secret));
        await service.EnableAsync(_userId, totp.ComputeTotp(clock.GetUtcNow().UtcDateTime), CancellationToken.None);

        // Someone who holds the password and a session, but not the second factor.
        for (var attempt = 0; attempt < TwoFactorService.MaxFailedLoginCodes; attempt++)
        {
            var wrong = await Assert.ThrowsAsync<AuthException>(() =>
                service.DisableAsync(_userId, Password, "000000", CancellationToken.None));
            Assert.Equal("totp_invalid", wrong.Code);
        }

        // Even the right code is refused while locked ...
        clock.Advance(TimeSpan.FromSeconds(60));
        var locked = await Assert.ThrowsAsync<AuthException>(() => service.DisableAsync(
            _userId,
            Password,
            totp.ComputeTotp(clock.GetUtcNow().UtcDateTime),
            CancellationToken.None));
        Assert.Equal("totp_locked", locked.Code);

        // ... and the same counter guards the login.
        await using var read = _factory.CreateDbContext();
        var user = await read.Users.AsNoTracking().FirstAsync(item => item.Id == _userId);
        var lockedLogin = await Assert.ThrowsAsync<AuthException>(() => service.VerifyLoginAsync(
            user,
            totp.ComputeTotp(clock.GetUtcNow().UtcDateTime),
            CancellationToken.None));
        Assert.Equal("totp_locked", lockedLogin.Code);

        clock.Advance(TwoFactorService.FailedLoginLockout);
        await service.DisableAsync(
            _userId,
            Password,
            totp.ComputeTotp(clock.GetUtcNow().UtcDateTime),
            CancellationToken.None);
    }

    [Fact]
    public async Task Disable_With_A_Wrong_Password_Does_Not_Count_Against_The_Code_Limit()
    {
        var service = CreateService();
        var setup = await service.SetupAsync(_userId, Password, CancellationToken.None);
        var totp = new Totp(Base32Encoding.ToBytes(setup.Secret));
        var codes = await service.EnableAsync(_userId, totp.ComputeTotp(), CancellationToken.None);

        for (var attempt = 0; attempt < TwoFactorService.MaxFailedLoginCodes + 2; attempt++)
        {
            await Assert.ThrowsAsync<AuthException>(() =>
                service.DisableAsync(_userId, "wrong-password", "000000", CancellationToken.None));
        }

        // The owner is not locked out by someone who does not know the password.
        await service.DisableAsync(_userId, Password, codes[0], CancellationToken.None);
    }

    [Fact]
    public async Task Recovery_Codes_Still_Work_When_The_Secret_Cannot_Be_Decrypted()
    {
        var service = CreateService();
        var setup = await service.SetupAsync(_userId, Password, CancellationToken.None);
        var totp = new Totp(Base32Encoding.ToBytes(setup.Secret));
        var codes = await service.EnableAsync(_userId, totp.ComputeTotp(), CancellationToken.None);

        // The key ring was lost: a new server process cannot read the secret.
        var afterKeyLoss = CreateService();
        await using var read = _factory.CreateDbContext();
        var user = await read.Users.AsNoTracking().FirstAsync(item => item.Id == _userId);

        // The authenticator cannot be checked; the answer names the way out
        // instead of claiming the code was wrong.
        var unavailable = await Assert.ThrowsAsync<AuthException>(() =>
            afterKeyLoss.VerifyLoginAsync(user, "123456", CancellationToken.None));
        Assert.Equal("two_factor_unavailable", unavailable.Code);

        // A recovery code signs in, exactly once ...
        Assert.True(await afterKeyLoss.VerifyLoginAsync(user, codes[0], CancellationToken.None));
        await Assert.ThrowsAsync<AuthException>(() =>
            afterKeyLoss.VerifyLoginAsync(user, codes[0], CancellationToken.None));

        // ... and another one turns two-factor authentication off, so that
        // it can be set up again.
        await afterKeyLoss.DisableAsync(_userId, Password, codes[1], CancellationToken.None);
        await using var db = _factory.CreateDbContext();
        Assert.Null((await db.Users.AsNoTracking().FirstAsync(item => item.Id == _userId)).TotpEnabledAt);
        var again = await afterKeyLoss.SetupAsync(_userId, Password, CancellationToken.None);
        Assert.False(string.IsNullOrWhiteSpace(again.Secret));
    }

    [Fact]
    public async Task Setup_RejectsWrongPassword()
    {
        var service = CreateService();
        await Assert.ThrowsAsync<AuthException>(() =>
            service.SetupAsync(_userId, "wrong-password", CancellationToken.None));
    }

    [Fact]
    public async Task Confirming_the_setup_is_locked_after_too_many_wrong_codes()
    {
        var service = CreateService();
        var setup = await service.SetupAsync(_userId, Password, CancellationToken.None);

        // Confirming needs no password: a stolen session could otherwise
        // guess until a code fits and switch on a second factor of its own.
        for (var attempt = 0; attempt < TwoFactorService.MaxFailedLoginCodes; attempt++)
        {
            var wrong = await Assert.ThrowsAsync<AuthException>(() =>
                service.EnableAsync(_userId, "000000", CancellationToken.None));
            Assert.Equal("totp_invalid", wrong.Code);
        }

        var code = new Totp(Base32Encoding.ToBytes(setup.Secret)).ComputeTotp();
        var locked = await Assert.ThrowsAsync<AuthException>(() =>
            service.EnableAsync(_userId, code, CancellationToken.None));
        Assert.Equal("totp_locked", locked.Code);
    }

    [Fact]
    public async Task A_setup_that_was_never_confirmed_expires()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var service = CreateService(clock);
        var setup = await service.SetupAsync(_userId, Password, CancellationToken.None);

        clock.Advance(TwoFactorService.PendingSetupLifetime + TimeSpan.FromSeconds(1));
        var code = new Totp(Base32Encoding.ToBytes(setup.Secret)).ComputeTotp(clock.GetUtcNow().UtcDateTime);

        var expired = await Assert.ThrowsAsync<AuthException>(() =>
            service.EnableAsync(_userId, code, CancellationToken.None));
        Assert.Equal("two_factor_not_setup", expired.Code);

        // A secret left behind by an earlier server run cannot be confirmed
        // either; the setup is simply started again.
        var afterRestart = CreateService(clock);
        await Assert.ThrowsAsync<AuthException>(() =>
            afterRestart.EnableAsync(_userId, code, CancellationToken.None));
        var again = await afterRestart.SetupAsync(_userId, Password, CancellationToken.None);
        var fresh = new Totp(Base32Encoding.ToBytes(again.Secret)).ComputeTotp(clock.GetUtcNow().UtcDateTime);
        Assert.Equal(8, (await afterRestart.EnableAsync(_userId, fresh, CancellationToken.None)).Count);
    }

    [Fact]
    public async Task A_sign_in_does_not_hand_its_code_step_back_to_the_caller()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var service = CreateService(clock);
        var setup = await service.SetupAsync(_userId, Password, CancellationToken.None);
        var totp = new Totp(Base32Encoding.ToBytes(setup.Secret));
        await service.EnableAsync(_userId, totp.ComputeTotp(clock.GetUtcNow().UtcDateTime), CancellationToken.None);

        await using var db = _factory.CreateDbContext();
        var user = await db.Users.FirstAsync(item => item.Id == _userId);
        var before = user.TotpLastUsedStep;

        clock.Advance(TimeSpan.FromSeconds(90));
        Assert.True(await service.VerifyLoginAsync(
            user,
            totp.ComputeTotp(clock.GetUtcNow().UtcDateTime),
            CancellationToken.None));

        // The step is claimed in the database with a conditional update. The
        // caller saves this entity later, together with the session: had the
        // step been written into it, a slower sign-in would overwrite a newer
        // step claimed in between, and that step's code would work again.
        Assert.Equal(before, user.TotpLastUsedStep);
        await db.SaveChangesAsync();
        await using var check = _factory.CreateDbContext();
        Assert.True((await check.Users.AsNoTracking().FirstAsync(item => item.Id == _userId)).TotpLastUsedStep > before);
    }

    private TwoFactorService CreateService(TimeProvider? clock = null) => new(
        _factory,
        new EphemeralDataProtectionProvider(),
        _hasher,
        _recoveryCodes,
        clock ?? TimeProvider.System);

    private sealed class ManualTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    public void Dispose() => _factory.Dispose();
}
