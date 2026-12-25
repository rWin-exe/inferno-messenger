using Inferno.Client.Services;
using Xunit;

namespace Inferno.IntegrationTests;

/// <summary>
/// "Verifiziert" between real clients: Anna compares the safety number with
/// Bert, it stays over a restart of her app, and a new identity of Bert's
/// turns it into "changed" until she compares again.
/// </summary>
public sealed class ContactVerificationTests : IDisposable
{
    private readonly InfernoServerFactory _factory = new(new Dictionary<string, string?>
    {
        // Several devices sign in from one address.
        ["Inferno:RateLimits:AuthPermit"] = "1000"
    });

    private readonly string _annaDirectory = Path.Combine(Path.GetTempPath(), $"inferno-client-{Guid.NewGuid():N}");

    public void Dispose()
    {
        _factory.Dispose();
        try
        {
            Directory.Delete(_annaDirectory, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task A_Compared_Safety_Number_Is_Verified_Until_The_Identity_Changes()
    {
        var admin = await _factory.RegisterFirstAdminAsync("anna");
        await _factory.RegisterInvitedUserAsync(admin.AccessToken, "bert");
        using var bertPhone = await ClientDevice.SignInAsync(_factory, "bert");
        var bert = bertPhone.UserId;

        Guid anna;
        using (var annaPhone = await ClientDevice.SignInAsync(_factory, "anna", _annaDirectory))
        {
            anna = annaPhone.UserId;
            var number = await annaPhone.E2ee.GetSafetyNumberAsync(bert);
            Assert.NotNull(number);
            Assert.Equal(ContactVerification.Unverified, annaPhone.E2ee.VerificationOf(bert));

            // A number that is not the one on her screen verifies nothing.
            var other = string.Join("  /  ", number.Split("  /  ").Reverse());
            Assert.Equal(SafetyNumberCheck.Outdated, annaPhone.E2ee.MarkVerified(bert, other));
            Assert.Equal(SafetyNumberCheck.NotACode, annaPhone.E2ee.VerifyScannedCode(bert, "https://example.com"));
            Assert.Equal(ContactVerification.Unverified, annaPhone.E2ee.VerificationOf(bert));

            // She scans the code on Bert's screen: the same number.
            var told = 0;
            annaPhone.E2ee.ContactVerificationChanged += () => told++;
            Assert.Equal(SafetyNumberCheck.Verified, annaPhone.E2ee.VerifyScannedCode(bert, await CodeOnScreenAsync(bertPhone, anna)));
            Assert.Equal(ContactVerification.Verified, annaPhone.E2ee.VerificationOf(bert));
            Assert.Equal(1, told);

            // Only her device knows: Bert has not compared, and nobody
            // verifies the own account.
            Assert.Equal(ContactVerification.Unverified, bertPhone.E2ee.VerificationOf(anna));
            Assert.Equal(ContactVerification.Unverified, annaPhone.E2ee.VerificationOf(anna));
        }

        // Bert loses his phone and starts over with a new identity.
        using var bertTablet = await ClientDevice.SignInAsync(_factory, "bert");
        await bertTablet.E2ee.CreateNewAccountIdentityAsync(ClientDevice.Password);
        var newCode = await CodeOnScreenAsync(bertTablet, anna);

        using (var annaPhone = await ClientDevice.SignInAsync(_factory, "anna", _annaDirectory))
        {
            // Remembered over the restart, until she looks again.
            Assert.Equal(ContactVerification.Verified, annaPhone.E2ee.VerificationOf(bert));

            // Looking at the number shows the change: the new number, waiting
            // for her to accept it, and no longer verified.
            var changed = await annaPhone.E2ee.GetSafetyNumberAsync(bert);
            Assert.NotNull(changed);
            Assert.Contains(bert, annaPhone.E2ee.PendingDeviceChanges);
            Assert.Equal(ContactVerification.Changed, annaPhone.E2ee.VerificationOf(bert));
            Assert.Equal(SafetyNumberCheck.ChangePending, annaPhone.E2ee.MarkVerified(bert, changed));
            Assert.Equal(SafetyNumberCheck.ChangePending, annaPhone.E2ee.VerifyScannedCode(bert, newCode));

            // Accepting the change is not comparing it.
            Assert.True(annaPhone.E2ee.AcceptPendingDeviceChanges());
            Assert.Equal(ContactVerification.Changed, annaPhone.E2ee.VerificationOf(bert));
        }

        using (var annaPhone = await ClientDevice.SignInAsync(_factory, "anna", _annaDirectory))
        {
            // Still changed after a restart: it never turns verified by itself.
            Assert.Equal(ContactVerification.Changed, annaPhone.E2ee.VerificationOf(bert));
            Assert.Equal(SafetyNumberCheck.Verified, annaPhone.E2ee.VerifyScannedCode(bert, newCode));
            Assert.Equal(ContactVerification.Verified, annaPhone.E2ee.VerificationOf(bert));

            Assert.True(annaPhone.E2ee.WithdrawVerification(bert));
            Assert.Equal(ContactVerification.Unverified, annaPhone.E2ee.VerificationOf(bert));
        }

        using (var annaPhone = await ClientDevice.SignInAsync(_factory, "anna", _annaDirectory))
        {
            Assert.Equal(ContactVerification.Unverified, annaPhone.E2ee.VerificationOf(bert));

            // Comparing the digits works as well as scanning.
            var number = await annaPhone.E2ee.GetSafetyNumberAsync(bert);
            Assert.Equal(SafetyNumberCheck.Verified, annaPhone.E2ee.MarkVerified(bert, number!));
            Assert.Equal(ContactVerification.Verified, annaPhone.E2ee.VerificationOf(bert));
        }
    }

    /// <summary>The QR code a device shows in its whisper with <paramref name="peer"/>.</summary>
    private static async Task<string> CodeOnScreenAsync(ClientDevice device, Guid peer)
    {
        var number = await device.E2ee.GetSafetyNumberAsync(peer);
        Assert.NotNull(number);
        var code = SafetyNumberCode.Encode(device.UserId, peer, number);
        Assert.NotNull(code);
        return code;
    }
}
