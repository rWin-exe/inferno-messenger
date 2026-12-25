using System.Net;
using System.Net.Http.Json;
using Inferno.Shared.Contracts;
using Xunit;

namespace Inferno.IntegrationTests;

public sealed class PasskeyEndpointTests
{
    [Fact]
    public async Task Ceremony_page_and_completion_require_the_poll_secret()
    {
        await using var factory = new InfernoServerFactory(new Dictionary<string, string?>
        {
            ["Inferno:Passkeys:Enabled"] = "true"
        });
        var admin = await factory.RegisterFirstAdminAsync();
        using var client = factory.CreateClientWithToken(admin.AccessToken);

        using var begin = await client.PostAsJsonAsync(
            "/api/me/passkeys/register/begin",
            new PasskeyRegisterBeginRequest("test", "a-very-long-test-password"));
        begin.EnsureSuccessStatusCode();
        var ceremony = await InfernoServerFactory.ReadJsonAsync<PasskeyCeremonyDto>(begin);

        using var withoutSecret = await client.GetAsync(ceremony.BrowserPath);
        Assert.Equal(HttpStatusCode.NotFound, withoutSecret.StatusCode);

        using var withSecret = await client.GetAsync(
            $"{ceremony.BrowserPath}?secret={Uri.EscapeDataString(ceremony.PollSecret)}");
        Assert.Equal(HttpStatusCode.OK, withSecret.StatusCode);

        // Only the page's own nonce-tagged style and script may run.
        var csp = string.Join(' ', withSecret.Headers.GetValues("Content-Security-Policy"));
        Assert.DoesNotContain("unsafe-inline", csp, StringComparison.Ordinal);
        var nonce = System.Text.RegularExpressions.Regex.Match(csp, "script-src 'nonce-([^']+)'").Groups[1].Value;
        Assert.False(string.IsNullOrEmpty(nonce));
        var page = await withSecret.Content.ReadAsStringAsync();
        Assert.Contains($"<script nonce=\"{nonce}\">", page, StringComparison.Ordinal);

        using var missingSecretCompletion = await client.PostAsJsonAsync(
            $"/api/passkeys/register/{ceremony.CeremonyId}/complete",
            new { });
        Assert.Equal(HttpStatusCode.BadRequest, missingSecretCompletion.StatusCode);
    }

    [Fact]
    public async Task Adding_a_passkey_needs_the_password_not_only_a_session()
    {
        // A stolen access token must not be enough to plant a passkey: it
        // would keep working after a password change and skip 2FA.
        await using var factory = new InfernoServerFactory(new Dictionary<string, string?>
        {
            ["Inferno:Passkeys:Enabled"] = "true"
        });
        var admin = await factory.RegisterFirstAdminAsync();
        using var client = factory.CreateClientWithToken(admin.AccessToken);

        using var withoutPassword = await client.PostAsJsonAsync(
            "/api/me/passkeys/register/begin",
            new PasskeyRegisterBeginRequest("test"));
        using var wrongPassword = await client.PostAsJsonAsync(
            "/api/me/passkeys/register/begin",
            new PasskeyRegisterBeginRequest("test", "not-the-password"));

        // 400, not 401: the session is fine, the client must not refresh it.
        Assert.Equal(HttpStatusCode.BadRequest, withoutPassword.StatusCode);
        Assert.Equal("current_password_invalid", await TestHttp.ReadErrorCodeAsync(withoutPassword));
        Assert.Equal(HttpStatusCode.BadRequest, wrongPassword.StatusCode);
        Assert.Equal("current_password_invalid", await TestHttp.ReadErrorCodeAsync(wrongPassword));
    }
}
